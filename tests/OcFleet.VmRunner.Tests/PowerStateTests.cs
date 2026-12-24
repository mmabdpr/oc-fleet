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

    // Test kind: state-based unit test for the field Parallels Desktop actually emits.
    [Theory]
    [InlineData("""[{"State":"running"}]""", "Running")]
    [InlineData("""[{"State":"stopped"}]""", "Stopped")]
    [InlineData("""[{"State":"suspended"}]""", "Suspended")]
    [InlineData("""[{"State":"paused"}]""", "Paused")]
    [InlineData("""[{"State":"resuming"}]""", "Unknown")]
    [InlineData("""[{"State":3}]""", "Unknown")]
    [InlineData("""[{"State":3,"Status":"running"}]""", "Unknown")]
    [InlineData("""[{"State":"stopped","Status":"running"}]""", "Stopped")]
    [InlineData("""[{"Status":3}]""", "Unknown")]
    public void ParsePrefersTheStateFieldAndNeverFallsBackPastAMalformedOne(string json, string expectedName)
    {
        // Arrange
        // Act
        var state = ParallelsState.Parse(json);

        // Assert
        Assert.Equal(Enum.Parse<VmPowerState>(expectedName), state);
    }

    // Test kind: contract test that a trimmed real listing (nested lowercase "state" keys included) reads as running.
    [Fact]
    public void ParseReadsTheTopLevelStateOfARealListing()
    {
        // Arrange
        const string json = """
            [
              {
                "ID": "00000000-0000-0000-0000-000000000000",
                "Name": "example",
                "Type": "VM",
                "State": "running",
                "OS": "ubuntu",
                "Uptime": "231261",
                "Home path": "\/path\/config.pvs",
                "GuestTools": { "state": "installed", "version": "27.1.0-58756" },
                "Network": { "Card0": { "state": "disconnected" } }
              }
            ]
            """;

        // Act
        var state = ParallelsState.Parse(json);

        // Assert
        Assert.Equal(VmPowerState.Running, state);
    }

    // Test kind: collaboration test that QueryState accepts the real listing shape with the argv unchanged.
    [Fact]
    public void QueryStateReadsTheStateFieldOfARealListing()
    {
        // Arrange
        var (driver, process) = Verified();
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes("""[{"ID":"x","Type":"VM","State":"running","GuestTools":{"state":"installed"}}]"""), []);

        // Act
        var state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Running, state);
        Assert.Equal(["list", "--info", "--json", SelectedId], process.Requests[^1].Arguments);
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

    // Test kind: state-based unit test for the platform codes treated as contention.
    [Theory]
    [InlineData("Windows", unchecked((int)0x80070020), true)]
    [InlineData("Windows", unchecked((int)0x80070021), true)]
    [InlineData("Windows", 11, false)]
    [InlineData("Windows", unchecked((int)0x80070005), false)]
    [InlineData("Linux", 11, true)]
    [InlineData("Linux", 35, false)]
    [InlineData("Linux", unchecked((int)0x80070020), false)]
    [InlineData("MacOS", 35, true)]
    [InlineData("MacOS", 11, false)]
    [InlineData("MacOS", 13, false)]
    public void IsContentionRecognizesOnlyThePlatformCodes(string platformName, int hresult, bool expected)
    {
        // Arrange
        var error = new IOException("probe", hresult);

        // Act
        var contention = FileRunLock.IsContention(error, Enum.Parse<LockPlatform>(platformName));

        // Assert
        Assert.Equal(expected, contention);
    }

    // Test kind: state-based unit test for platform detection.
    [Theory]
    [InlineData(true, false, "Windows")]
    [InlineData(false, true, "MacOS")]
    [InlineData(false, false, "Linux")]
    public void DetectMapsOperatingSystemFlagsToAPlatform(bool windows, bool macOS, string expectedName)
    {
        // Arrange
        // Act
        var platform = FileRunLock.Detect(windows, macOS);

        // Assert
        Assert.Equal(Enum.Parse<LockPlatform>(expectedName), platform);
    }

    // Test kind: true external-boundary test that an injected platform decides what counts as contention.
    [Fact]
    public void FileRunLockUsesTheInjectedPlatformToClassifyContention()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root, LockPlatform.Windows);
        using var first = gate.Acquire(SelectedId);

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId));

        // Assert
        Assert.Equal("run_lock_unavailable", error.Code);
    }

    // Test kind: true external-boundary test that a failing lock-file open that is not contention is unavailable.
    [Fact]
    public void FileRunLockTranslatesNonContentionOpenFailuresToUnavailable()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        Directory.CreateDirectory(state.PathFor("vm-lock-dir.lock"));
        var gate = new FileRunLock(state.Root);

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire("lock-dir"));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that permission denial opening the lock is unavailable.
    [Fact]
    public void FileRunLockTranslatesPermissionDenialToUnavailable()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var locks = state.PathFor("locks");
        Directory.CreateDirectory(locks);
        File.WriteAllText(Path.Combine(locks, "vm-denied.lock"), string.Empty);
        File.SetUnixFileMode(Path.Combine(locks, "vm-denied.lock"), UnixFileMode.None);
        var gate = new FileRunLock(locks);

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire("denied"));

        // Assert
        Assert.Equal("run_lock_unavailable", error.Code);
    }

    // Test kind: true external-boundary test that a read-only lock directory is unavailable.
    [Fact]
    public void FileRunLockTranslatesDirectoryPermissionDenialToUnavailable()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var parent = state.PathFor("parent");
        Directory.CreateDirectory(parent);
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var gate = new FileRunLock(Path.Combine(parent, "locks"));
        try
        {
            // Act
            var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId));

            // Assert
            Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Test kind: true external-boundary test that a persisted in-use record refuses the next acquisition.
    [Fact]
    public void FileRunLockRefusesTheNextRunWhileTheInUseRecordExists()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using (var first = gate.Acquire(SelectedId))
        {
            first.MarkAgentInUse("agent launching");
        }

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId));

        // Assert
        Assert.Contains("could not verify", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that clearing the record lets the next run in.
    [Fact]
    public void FileRunLockAdmitsTheNextRunAfterTheInUseRecordIsCleared()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using (var first = gate.Acquire(SelectedId))
        {
            first.MarkAgentInUse("agent launching");
            first.ClearAgentInUse();
        }

        // Act
        var second = gate.Acquire(SelectedId);

        // Assert
        Assert.NotNull(second);
        second.Dispose();
    }

    // Test kind: true external-boundary test that clearing a record that is already gone is harmless.
    [Fact]
    public void FileRunLockClearIsIdempotent()
    {
        // Arrange
        using var state = new TestWorkspace();
        using var lease = new FileRunLock(state.Root).Acquire(SelectedId);

        // Act
        var clear = Record.Exception(lease.ClearAgentInUse);

        // Assert
        Assert.Null(clear);
    }

    // Test kind: true external-boundary test that a failed record write is an unavailable error.
    [Fact]
    public void FileRunLockRefusesToMarkWhenTheRecordCannotBeWritten()
    {
        // Arrange
        using var state = new TestWorkspace();
        using var lease = new FileRunLock(state.Root).Acquire(SelectedId);
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}.unsafe"));

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => lease.MarkAgentInUse("agent launching"));

        // Assert
        Assert.Contains("will not be launched", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that a record that cannot be removed is an unavailable error.
    [Fact]
    public void FileRunLockReportsARecordThatCannotBeCleared()
    {
        // Arrange
        using var state = new TestWorkspace();
        using var lease = new FileRunLock(state.Root).Acquire(SelectedId);
        var marker = state.PathFor($"vm-{SelectedId}.unsafe");
        Directory.CreateDirectory(marker);
        File.WriteAllText(Path.Combine(marker, "child"), "x");

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(lease.ClearAgentInUse);

        // Assert
        Assert.Contains("stay blocked", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that a marker access error makes the VM unavailable.
    [Fact]
    public void FileRunLockTreatsAnUnreadableMarkerAsUnavailable()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}.unsafe"));

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that a failed marker probe releases the lock.
    [Fact]
    public void FileRunLockReleasesTheLockWhenTheMarkerIsUnreadable()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}.unsafe"));

        // Act
        var refused = Record.Exception(() => gate.Acquire(SelectedId));

        // Assert
        Assert.IsType<RunLockUnavailableException>(refused);
        using var reopened = new FileStream(state.PathFor($"vm-{SelectedId}.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(reopened.CanWrite);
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
