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
        VmPowerState state = ParallelsState.Parse(json);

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
        VmPowerState expected = Enum.Parse<VmPowerState>(expectedName);

        // Act
        VmPowerState state = ParallelsState.Parse(json);

        // Assert
        Assert.Equal(expected, state);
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
        VmPowerState state = ParallelsState.Parse(json);

        // Assert
        Assert.Equal(VmPowerState.Running, state);
    }

    // Test kind: collaboration test that QueryState accepts the real listing shape with the argv unchanged.
    [Fact]
    public void QueryStateReadsTheStateFieldOfARealListing()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = Verified();
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes("""[{"ID":"x","Type":"VM","State":"running","GuestTools":{"state":"installed"}}]"""), []);

        // Act
        VmPowerState state = driver.QueryState();

        // Assert
        Assert.Equal(VmPowerState.Running, state);
        Assert.Equal(["list", "--info", "--json", SelectedId], process.Requests[^1].Arguments);
    }

    // Test kind: contract test for the query argv against the process port.
    [Fact]
    public void QueryStateListsOnlyThePinnedIdentityAndReturnsStatus()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = Verified();
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes("""[{"Status":"running"}]"""), []);

        // Act
        VmPowerState state = driver.QueryState();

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
        (ParallelsDriver? driver, FakeProcessPort? process) = Verified();
        const string body = """[{"Status":"resuming\u001b[31m-now"}]""";
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes(body), []);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains("unsupported status 'resuming??31m-now'", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test that an overlong unsupported status is truncated.
    [Fact]
    public void QueryStateTruncatesOverlongUnsupportedStatus()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = Verified();
        var body = $$"""[{"Status":"{{new string('x', 100)}}"}]""";
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes(body), []);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains($"unsupported status '{new string('x', 40)}'", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test that malformed output is distinguished from an unsupported status.
    [Fact]
    public void QueryStateReportsMalformedOutputDistinctly()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = Verified();
        process.RunHandler = _ => new ProcessResult(0, System.Text.Encoding.UTF8.GetBytes("not json"), []);

        // Act
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains("output is malformed", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("unsupported status", error.Message, StringComparison.Ordinal);
    }

    // Test kind: contract test for the resume argv.
    [Fact]
    public void ResumeTargetsPinnedIdentity()
    {
        // Arrange
        (ParallelsDriver? driver, FakeProcessPort? process) = Verified();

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
        DriverUnavailableException error = Assert.Throws<DriverUnavailableException>(() => driver.QueryState());

        // Assert
        Assert.Contains("not been verified", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test for the file ownership registry: distinct runs on the
    // same VM coexist and each record is reported active while its handle is held.
    [Fact]
    public void FileRunLockAllowsConcurrentRunsForTheSameVm()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IRunLease first = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        using IRunLease second = gate.Acquire(SelectedId, "run-b", AgentScripts.DefaultGuestRoot);

        // Assert
        Assert.NotNull(second);
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);
        Assert.Equal(2, candidates.Count);
        Assert.All(candidates, candidate => Assert.True(candidate.Active));
        Assert.Contains(candidates, candidate => candidate.RunId == "run-a");
        Assert.Contains(candidates, candidate => candidate.RunId == "run-b");
    }

    // Test kind: true external-boundary test that the same run identity cannot own two records.
    [Fact]
    public void FileRunLockRejectsADuplicateRunIdentityForTheSameVm()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IRunLease first = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        RunLockHeldException error = Assert.Throws<RunLockHeldException>(() => gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot));

        // Assert
        Assert.Contains("already owns a record", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that a record with no holder is a stale candidate.
    [Fact]
    public void FileRunLockReportsARecordWithoutAHolderAsStale()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot).Dispose();

        // Act
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);

        // Assert
        RunCandidate candidate = Assert.Single(candidates);
        Assert.Equal("run-a", candidate.RunId);
        Assert.False(candidate.Legacy);
        Assert.False(candidate.Active);
    }

    // Test kind: true external-boundary test that acquiring a stale record makes it active.
    [Fact]
    public void FileRunLockAcquireStaleMakesTheCandidateActive()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot).Dispose();
        RunCandidate candidate = Assert.Single(gate.Inspect(SelectedId));

        // Act
        using IRunLease? lease = gate.AcquireStale(SelectedId, candidate);

        // Assert
        Assert.NotNull(lease);
        RunCandidate active = Assert.Single(gate.Inspect(SelectedId));
        Assert.True(active.Active);
    }

    // Test kind: true external-boundary test that a second recovery cannot acquire a stale record.
    [Fact]
    public void FileRunLockAcquireStaleReturnsNullWhileAnotherRecoveryHoldsTheRecord()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot).Dispose();
        RunCandidate candidate = Assert.Single(gate.Inspect(SelectedId));
        using IRunLease? first = gate.AcquireStale(SelectedId, candidate);

        // Act
        IRunLease? second = gate.AcquireStale(SelectedId, candidate);

        // Assert
        Assert.Null(second);
    }

    // Test kind: true external-boundary test that acquiring a vanished stale record reports absence.
    [Fact]
    public void FileRunLockAcquireStaleReturnsNullWhenTheRecordVanished()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        var candidate = new RunCandidate("run-gone", Legacy: false, Active: false);

        // Act
        IRunLease? lease = gate.AcquireStale(SelectedId, candidate);

        // Assert
        Assert.Null(lease);
    }

    // Test kind: true external-boundary test that clearing removes only this run's record.
    [Fact]
    public void FileRunLockClearRemovesOnlyItsOwnRecord()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IRunLease first = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);
        using IRunLease second = gate.Acquire(SelectedId, "run-b", AgentScripts.DefaultGuestRoot);

        // Act
        first.Clear();

        // Assert
        RunCandidate remaining = Assert.Single(gate.Inspect(SelectedId));
        Assert.Equal("run-b", remaining.RunId);
        Assert.True(remaining.Active);
    }

    // Test kind: true external-boundary test that clearing a record that is already gone is harmless.
    [Fact]
    public void FileRunLockClearIsIdempotent()
    {
        // Arrange
        using var state = new TestWorkspace();
        using IRunLease lease = new FileRunLock(state.Root).Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);
        lease.Clear();

        // Act
        Exception clear = Record.Exception(lease.Clear);

        // Assert
        Assert.Null(clear);
    }

    // Test kind: true external-boundary test that a record that cannot be removed is reported as unavailable.
    [Fact]
    public void FileRunLockReportsARecordThatCannotBeCleared()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);
        var vmDirectory = state.PathFor($"vm-{SelectedId}");
        File.SetUnixFileMode(vmDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // Act
            RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(lease.Clear);

            // Assert
            Assert.Contains("cannot clear the run ownership record", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(vmDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Test kind: true external-boundary test that a failed acquisition reports unavailable storage.
    [Fact]
    public void FileRunLockReportsStorageErrorsDistinctlyFromContention()
    {
        // Arrange
        using var state = new TestWorkspace();
        var blocker = state.PathFor("blocker");
        File.WriteAllText(blocker, "not a directory");
        var gate = new FileRunLock(blocker);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot));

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

    // Test kind: state-based unit test for the duplicate-record error codes.
    [Theory]
    [InlineData(17, true)]
    [InlineData(unchecked((int)0x80070050), true)]
    [InlineData(unchecked((int)0x800700B7), true)]
    [InlineData(11, false)]
    public void IsAlreadyExistsRecognizesOnlyTheRecordExistsCodes(int hresult, bool expected)
    {
        // Arrange
        var error = new IOException("probe", hresult);

        // Act
        var exists = FileRunLock.IsAlreadyExists(error);

        // Assert
        Assert.Equal(expected, exists);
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
        LockPlatform platform = FileRunLock.Detect(windows, macOS);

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
        using IRunLease first = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect(SelectedId));

        // Assert
        Assert.Equal("run_lock_unavailable", error.Code);
    }

    // Test kind: true external-boundary test that a non-contention open failure is unavailable.
    [Fact]
    public void FileRunLockTranslatesNonContentionOpenFailuresToUnavailable()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var vmDirectory = state.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        File.SetUnixFileMode(vmDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var gate = new FileRunLock(state.Root);
        try
        {
            // Act
            RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot));

            // Assert
            Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(vmDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Test kind: true external-boundary test that permission denial reading the registry is unavailable.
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
        var vmDirectory = Path.Combine(locks, "vm-denied");
        Directory.CreateDirectory(vmDirectory);
        File.WriteAllText(Path.Combine(vmDirectory, "run-run-a.lock"), string.Empty);
        File.SetUnixFileMode(vmDirectory, UnixFileMode.None);
        var gate = new FileRunLock(locks);
        try
        {
            // Act
            RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect("denied"));

            // Assert
            Assert.Equal("run_lock_unavailable", error.Code);
        }
        finally
        {
            File.SetUnixFileMode(vmDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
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
            RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot));

            // Assert
            Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Test kind: true external-boundary test that a legacy unsafe marker is a stale candidate.
    [Fact]
    public void FileRunLockReportsALegacyUnsafeMarkerAsAStaleCandidate()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");

        // Act
        RunCandidate candidate = Assert.Single(gate.Inspect(SelectedId));

        // Assert
        Assert.Equal("run-legacy", candidate.RunId);
        Assert.True(candidate.Legacy);
        Assert.False(candidate.Active);
    }

    // Test kind: true external-boundary test that clearing an acquired legacy marker removes it.
    [Fact]
    public void FileRunLockClearRemovesAnAcquiredLegacyUnsafeMarker()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");
        RunCandidate candidate = Assert.Single(gate.Inspect(SelectedId));
        using IRunLease? lease = gate.AcquireStale(SelectedId, candidate);
        Assert.NotNull(lease);

        // Act
        lease.Clear();

        // Assert
        Assert.Empty(gate.Inspect(SelectedId));
    }

    // Test kind: true external-boundary test that an acquired legacy marker is reported active.
    [Fact]
    public void FileRunLockReportsAnAcquiredLegacyUnsafeMarkerAsActive()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");
        RunCandidate candidate = Assert.Single(gate.Inspect(SelectedId));
        using IRunLease? lease = gate.AcquireStale(SelectedId, candidate);
        Assert.NotNull(lease);

        // Act
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);

        // Assert
        RunCandidate active = Assert.Single(candidates);
        Assert.True(active.Legacy);
        Assert.True(active.Active);
        Assert.Equal("unknown", active.RunId);
    }

    // Test kind: true external-boundary test that the old VM-global lock file is ignored.
    [Fact]
    public void FileRunLockIgnoresTheOldGlobalLockFile()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using var legacy = new FileStream(
            state.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);

        // Act
        using IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Assert
        Assert.Equal("run-a", lease.RunId);
        Assert.Equal(SelectedId, lease.VmId);
    }

    // Test kind: true external-boundary test that a missing VM registry directory has no records.
    [Fact]
    public void FileRunLockInspectReturnsNoCandidatesWhenNothingExists()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);

        // Act
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);

        // Assert
        Assert.Empty(candidates);
    }

    // Test kind: true external-boundary test that an unreadable legacy marker is unavailable.
    [Fact]
    public void FileRunLockTreatsAnUnreadableLegacyMarkerAsUnavailable()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}.unsafe"));

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect(SelectedId));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that a record that vanishes before classification is skipped.
    [Fact]
    public void FileRunLockSkipsARecordThatVanishesBeforeClassification()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        var vmDirectory = state.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        File.CreateSymbolicLink(Path.Combine(vmDirectory, "run-run-gone.lock"), Path.Combine(vmDirectory, "missing"));

        // Act
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);

        // Assert
        Assert.Empty(candidates);
    }

    // Test kind: true external-boundary test that an unreadable record is unavailable.
    [Fact]
    public void FileRunLockTreatsAnUnreadableRecordAsUnavailable()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        var vmDirectory = state.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        var record = Path.Combine(vmDirectory, "run-run-a.lock");
        File.WriteAllText(record, string.Empty);
        File.SetUnixFileMode(record, UnixFileMode.None);
        try
        {
            // Act
            RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect(SelectedId));

            // Assert
            Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(record, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // Test kind: true external-boundary test that acquiring a stale record reports storage errors.
    [Fact]
    public void FileRunLockAcquireStaleReportsStorageFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}/run-run-a.lock"));
        var candidate = new RunCandidate("run-a", Legacy: false, Active: false);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.AcquireStale(SelectedId, candidate));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that an unsafe run identity is rejected before touching storage.
    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("has space")]
    public void FileRunLockRejectsAnUnsafeRunIdentity(string runId)
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId, runId, AgentScripts.DefaultGuestRoot));

        // Assert
        Assert.Contains("safe token", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that another active run is detected but the caller's
    // own record is excluded.
    [Fact]
    public void FileRunLockHasOtherActiveRunsExcludesTheCallersOwnRun()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IRunLease own = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        var other = gate.HasOtherActiveRuns(SelectedId, "run-a");

        // Assert
        Assert.False(other);
    }

    // Test kind: true external-boundary test that another held record is detected as active.
    [Fact]
    public void FileRunLockHasOtherActiveRunsDetectsAHeldPeerRecord()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IRunLease own = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);
        using IRunLease peer = gate.Acquire(SelectedId, "run-b", AgentScripts.DefaultGuestRoot);

        // Act
        var other = gate.HasOtherActiveRuns(SelectedId, "run-a");

        // Assert
        Assert.True(other);
    }

    // Test kind: true external-boundary test that lock and marker names sanitize the VM id.
    [Fact]
    public void FileRunLockNeutralizesPathCharactersInTheVmId()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);

        // Act
        using IRunLease lease = gate.Acquire("../evil/id", "run-a", AgentScripts.DefaultGuestRoot);

        // Assert
        Assert.Equal(["vm-___evil_id"], Directory.GetDirectories(state.Root).Select(Path.GetFileName));
        Assert.Equal(["run-run-a.lock"], Directory.GetFiles(state.PathFor("vm-___evil_id")).Select(Path.GetFileName));
    }

    // Test kind: true external-boundary test that different VMs do not share records.
    [Fact]
    public void FileRunLockKeepsDifferentVmsIndependent()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IRunLease first = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        using IRunLease second = gate.Acquire("99999999-2222-3333-4444-555555555555", "run-a", AgentScripts.DefaultGuestRoot);

        // Assert
        Assert.NotNull(second);
        Assert.False(gate.HasOtherActiveRuns("99999999-2222-3333-4444-555555555555", "run-a"));
    }

    // Test kind: true external-boundary test that a legacy marker is active while the old runner
    // still holds the VM-global lock, never a stale candidate.
    [Fact]
    public void FileRunLockReportsALegacyMarkerAsActiveWhileTheOldGlobalLockIsHeld()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");
        using var legacy = new FileStream(
            state.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);

        // Act
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);

        // Assert
        RunCandidate candidate = Assert.Single(candidates);
        Assert.Equal("run-legacy", candidate.RunId);
        Assert.True(candidate.Legacy);
        Assert.True(candidate.Active);
    }

    // Test kind: true external-boundary test that a leftover old lock file without a holder leaves
    // the legacy marker stale.
    [Fact]
    public void FileRunLockReportsALegacyMarkerAsStaleWhenTheOldGlobalLockIsOnlyLeftover()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.lock"), "old");

        // Act
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);

        // Assert
        RunCandidate candidate = Assert.Single(candidates);
        Assert.Equal("run-legacy", candidate.RunId);
        Assert.True(candidate.Legacy);
        Assert.False(candidate.Active);
    }

    // Test kind: true external-boundary test that stale acquisition re-probes the old lock while
    // the marker is held and refuses a legacy run whose old global lock is still held.
    [Fact]
    public void FileRunLockAcquireStaleReturnsNullWhenTheLegacyOldGlobalLockIsHeld()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");
        using var legacy = new FileStream(
            state.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var candidate = new RunCandidate("run-legacy", Legacy: true, Active: false);

        // Act
        using IRunLease? lease = gate.AcquireStale(SelectedId, candidate);

        // Assert
        Assert.Null(lease);
    }

    // Test kind: true external-boundary test that stale acquisition still acquires a legacy marker
    // whose old global lock is only a leftover unheld file.
    [Fact]
    public void FileRunLockAcquireStaleAcquiresALegacyMarkerWhenTheOldGlobalLockIsOnlyLeftover()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.lock"), "old");
        var candidate = new RunCandidate("run-legacy", Legacy: true, Active: false);

        // Act
        using IRunLease? lease = gate.AcquireStale(SelectedId, candidate);

        // Assert
        Assert.NotNull(lease);
        Assert.Equal("run-legacy", lease.RunId);
        Assert.Equal(SelectedId, lease.VmId);
    }

    // Test kind: true external-boundary test that an unreadable old global lock fails closed when
    // inspecting a legacy marker.
    [Fact]
    public void FileRunLockReportsAnUnreadableLegacyOldGlobalLockAsUnavailable()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}.lock"));

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect(SelectedId));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that an unreadable old global lock fails closed when
    // stale acquisition re-probes it.
    [Fact]
    public void FileRunLockAcquireStaleReportsAnUnreadableLegacyOldGlobalLockAsUnavailable()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-legacy");
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}.lock"));
        var candidate = new RunCandidate("run-legacy", Legacy: true, Active: false);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.AcquireStale(SelectedId, candidate));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that a legacy marker held by the old runner counts as
    // another active run even when its recorded id equals the caller's run id.
    [Fact]
    public void FileRunLockHasOtherActiveRunsDetectsAHeldLegacyRunEvenWithTheSameRunId()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-a");
        using var legacy = new FileStream(
            state.PathFor($"vm-{SelectedId}.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);

        // Act
        var other = gate.HasOtherActiveRuns(SelectedId, "run-a");

        // Assert
        Assert.True(other);
    }

    // Test kind: true external-boundary test that a leftover legacy marker without a held old lock
    // does not count as an active run.
    [Fact]
    public void FileRunLockHasOtherActiveRunsIgnoresAnUnheldLegacyMarker()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.unsafe"), "run-a");
        File.WriteAllText(state.PathFor($"vm-{SelectedId}.lock"), "old");

        // Act
        var other = gate.HasOtherActiveRuns(SelectedId, "run-a");

        // Assert
        Assert.False(other);
    }

    // Test kind: true external-boundary test that the per-VM power gate excludes a second holder.
    [Fact]
    public void FileRunLockPowerGateExcludesASecondHolderUntilReleased()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root, gateAttempts: 1, gateDelay: TimeSpan.Zero);
        using IPowerGateLease first = gate.AcquirePowerGate(SelectedId);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.AcquirePowerGate(SelectedId));

        // Assert
        Assert.Contains("power gate", error.Message, StringComparison.Ordinal);
        Assert.Equal(SelectedId, first.VmId);
    }

    // Test kind: true external-boundary test that the power gate can be reacquired after release.
    [Fact]
    public void FileRunLockPowerGateCanBeAcquiredAfterRelease()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root, gateAttempts: 1, gateDelay: TimeSpan.Zero);
        IPowerGateLease first = gate.AcquirePowerGate(SelectedId);
        first.Dispose();

        // Act
        using IPowerGateLease second = gate.AcquirePowerGate(SelectedId);

        // Assert
        Assert.Equal(SelectedId, second.VmId);
    }

    // Test kind: true external-boundary test that the power gate waits for the current holder and
    // acquires once it releases.
    [Fact]
    public void FileRunLockPowerGateWaitsForTheHolderToRelease()
    {
        // Arrange
        using var state = new TestWorkspace();
        var waits = 0;
        IPowerGateLease? first = null;
        var gate = new FileRunLock(
            state.Root,
            gateAttempts: 2,
            gateDelay: TimeSpan.Zero,
            gateWait: _ =>
            {
                waits++;
                first!.Dispose();
            });
        first = gate.AcquirePowerGate(SelectedId);

        // Act
        using IPowerGateLease second = gate.AcquirePowerGate(SelectedId);

        // Assert
        Assert.Equal(1, waits);
        Assert.Equal(SelectedId, second.VmId);
    }

    // Test kind: true external-boundary test that repeated gate contention fails closed after the
    // bounded number of waits without issuing power commands.
    [Fact]
    public void FileRunLockPowerGateTimesOutAfterBoundedWaits()
    {
        // Arrange
        using var state = new TestWorkspace();
        var waits = new List<TimeSpan>();
        var gate = new FileRunLock(
            state.Root,
            gateAttempts: 2,
            gateDelay: TimeSpan.Zero,
            gateWait: waits.Add);
        using IPowerGateLease first = gate.AcquirePowerGate(SelectedId);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.AcquirePowerGate(SelectedId));

        // Assert
        Assert.Equal(2, waits.Count);
        Assert.Contains("timed out waiting for the VM power gate", error.Message, StringComparison.Ordinal);
        Assert.Contains("no power command was issued", error.Message, StringComparison.Ordinal);
    }

    // Test kind: true external-boundary test that the power gate is held independently per VM.
    [Fact]
    public void FileRunLockPowerGateIsPerVm()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IPowerGateLease first = gate.AcquirePowerGate(SelectedId);

        // Act
        using IPowerGateLease second = gate.AcquirePowerGate("99999999-2222-3333-4444-555555555555");

        // Assert
        Assert.Equal("99999999-2222-3333-4444-555555555555", second.VmId);
    }

    // Test kind: true external-boundary test that the power gate file persists and is ignored by
    // the record inspection.
    [Fact]
    public void FileRunLockPowerGateFileIsNotReportedAsARecord()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using (IPowerGateLease powerGate = gate.AcquirePowerGate(SelectedId))
        {
            _ = powerGate.VmId;
        }

        // Act
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);

        // Assert
        Assert.Empty(candidates);
        Assert.True(File.Exists(state.PathFor($"vm-{SelectedId}/power.lock")));
    }

    // Test kind: true external-boundary test that a power gate storage failure fails closed.
    [Fact]
    public void FileRunLockPowerGateReportsStorageErrors()
    {
        // Arrange
        using var state = new TestWorkspace();
        Directory.CreateDirectory(state.PathFor($"vm-{SelectedId}/power.lock"));
        var gate = new FileRunLock(state.Root, gateAttempts: 1, gateDelay: TimeSpan.Zero);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.AcquirePowerGate(SelectedId));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        Assert.Equal("run_lock_unavailable", error.Code);
    }

    // Test kind: true external-boundary test that a power gate directory creation failure fails closed.
    [Fact]
    public void FileRunLockPowerGateReportsDirectoryCreationErrors()
    {
        // Arrange
        using var state = new TestWorkspace();
        var blocker = state.PathFor("blocker");
        File.WriteAllText(blocker, "not a directory");
        var gate = new FileRunLock(blocker, gateAttempts: 1, gateDelay: TimeSpan.Zero);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(() => gate.AcquirePowerGate(SelectedId));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        Assert.Equal("run_lock_unavailable", error.Code);
    }

    // Test kind: state-based unit test that only missing-file and proven-contention failures count
    // as a safe clear race.
    [Fact]
    public void IsClearRaceRecognizesOnlyMissingFilesAndProvenContention()
    {
        // Arrange
        var missingFile = new FileNotFoundException("gone");
        var missingDirectory = new DirectoryNotFoundException("gone");
        var unixContention = new IOException("busy", 11);
        var windowsContention = new IOException("sharing", unchecked((int)0x80070020));
        var diskError = new IOException("disk", 5);
        var denied = new UnauthorizedAccessException("denied");

        // Act
        var results = new[]
        {
            FileRunLock.IsClearRace(missingFile, LockPlatform.Linux),
            FileRunLock.IsClearRace(missingDirectory, LockPlatform.Linux),
            FileRunLock.IsClearRace(unixContention, LockPlatform.Linux),
            FileRunLock.IsClearRace(windowsContention, LockPlatform.Windows),
            FileRunLock.IsClearRace(diskError, LockPlatform.Linux),
            FileRunLock.IsClearRace(denied, LockPlatform.Linux),
        };

        // Assert
        Assert.Equal([true, true, true, true, false, false], results);
    }

    // Test kind: true external-boundary test that a record removed by a concurrent clearer is
    // treated as cleared instead of failing teardown.
    [Fact]
    public void FileRunLockClearTreatsAConcurrentRemovalAsCleared()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(
            state.Root,
            deleteRecord: path =>
            {
                File.Delete(path);
                throw new FileNotFoundException("the concurrent clearer removed the record", path);
            });
        using IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        lease.Clear();

        // Assert
        Assert.Empty(gate.Inspect(SelectedId));
    }

    // Test kind: true external-boundary test that a deleted record directory from a concurrent
    // clearer is treated as cleared.
    [Fact]
    public void FileRunLockClearTreatsAConcurrentDirectoryRemovalAsCleared()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(
            state.Root,
            deleteRecord: path =>
            {
                File.Delete(path);
                var parent = Path.GetDirectoryName(path)
                    ?? throw new InvalidOperationException("the record path has no directory");
                Directory.Delete(parent);
                throw new DirectoryNotFoundException("the concurrent clearer removed the directory");
            });
        using IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        lease.Clear();

        // Assert
        Assert.False(Directory.Exists(state.PathFor($"vm-{SelectedId}")));
    }

    // Test kind: true external-boundary test that a Windows sharing violation while another
    // clearer removes the record is treated as cleared.
    [Fact]
    public void FileRunLockClearTreatsAContendedWindowsDeletionAsCleared()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(
            state.Root,
            LockPlatform.Windows,
            deleteRecord: path =>
            {
                File.Delete(path);
                throw new IOException("sharing violation", unchecked((int)0x80070020));
            });
        using IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        lease.Clear();

        // Assert
        Assert.Empty(gate.Inspect(SelectedId));
    }

    // Test kind: true external-boundary test that a non-race I/O failure still fails a clear and
    // leaves the record.
    [Fact]
    public void FileRunLockClearStillFailsClosedForANonRaceIoFailure()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(
            state.Root,
            LockPlatform.Linux,
            deleteRecord: _ => throw new IOException("disk error", 5));
        using IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(lease.Clear);

        // Assert
        Assert.Contains("cannot clear the run ownership record", error.Message, StringComparison.Ordinal);
        Assert.Equal("run-a", Assert.Single(gate.Inspect(SelectedId)).RunId);
    }

    // Test kind: true external-boundary test for the exact recorded guest-root format.
    [Fact]
    public void FileRunLockAcquireWritesTheGuestRootInTheExactRecordFormat()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        const string guestRoot = "/var/tmp/oc-fleet-ui-custom";

        // Act
        using (IRunLease lease = gate.Acquire(SelectedId, "run-a", guestRoot))
        {
            _ = lease.RunId;
        }

        // Assert
        Assert.Equal(
            $"guest_root={guestRoot}\n",
            File.ReadAllText(state.PathFor($"vm-{SelectedId}/run-run-a.lock")));
    }

    // Test kind: true external-boundary test that a stale lease reads the recorded custom root.
    [Fact]
    public void FileRunLockReadsTheRecordedCustomGuestRootThroughAStaleLease()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        const string guestRoot = "/var/tmp/oc-fleet-ui-custom";
        using (IRunLease producer = gate.Acquire(SelectedId, "run-a", guestRoot))
        {
            _ = producer.RunId;
        }

        using IRunLease stale = gate.AcquireStale(SelectedId, new RunCandidate("run-a", Legacy: false, Active: false))
            ?? throw new InvalidOperationException("the stale record was not acquired");

        // Act
        var read = stale.ReadGuestRoot();

        // Assert
        Assert.Equal(guestRoot, read);
    }

    // Test kind: true external-boundary test; a guest-root write failure removes the new record
    // and fails closed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileRunLockAcquireRemovesTheRecordWhenWritingTheGuestRootFails(bool denied)
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(
            state.Root,
            writeGuestRoot: (_, _) =>
            {
                if (denied)
                {
                    throw new UnauthorizedAccessException("denied");
                }

                throw new IOException("disk full");
            });

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(
            () => gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        Assert.Empty(gate.Inspect(SelectedId));
        Assert.False(File.Exists(state.PathFor($"vm-{SelectedId}/run-run-a.lock")));
    }

    // Test kind: true external-boundary test; a failed record removal during a write failure still
    // reports the storage failure and leaves the unusable record for manual attention.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileRunLockAcquireStillFailsClosedWhenRemovingAFailedRecordFails(bool denied)
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(
            state.Root,
            deleteRecord: _ =>
            {
                if (denied)
                {
                    throw new UnauthorizedAccessException("denied");
                }

                throw new IOException("delete failed", 5);
            },
            writeGuestRoot: (_, _) => throw new IOException("disk full"));

        // Act
        RunLockUnavailableException error = Assert.Throws<RunLockUnavailableException>(
            () => gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot));

        // Assert
        Assert.Contains("storage error", error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(state.PathFor($"vm-{SelectedId}/run-run-a.lock")));
    }

    // Test kind: true external-boundary test; an unexpected guest-root write failure propagates and releases the record handle.
    [Fact]
    public void FileRunLockAcquireDisposesTheRecordHandleWhenWritingTheGuestRootThrowsUnexpectedly()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(
            state.Root,
            writeGuestRoot: (_, _) => throw new InvalidOperationException("unexpected"));

        // Act
        var error = Assert.Throws<InvalidOperationException>(
            () => gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot));

        // Assert
        Assert.Equal("unexpected", error.Message);
        var candidate = Assert.Single(gate.Inspect(SelectedId));
        Assert.False(candidate.Active);
    }

    // Test kind: true external-boundary test; a guest-root read failure returns null.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileRunLockReadGuestRootReturnsNullWhenReadingFails(bool denied)
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(
            state.Root,
            readGuestRoot: _ =>
            {
                if (denied)
                {
                    throw new UnauthorizedAccessException("denied");
                }

                throw new IOException("read failed");
            });
        using IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        var read = lease.ReadGuestRoot();

        // Assert
        Assert.Null(read);
    }

    // Test kind: true external-boundary test that a disposed lease cannot read a guest root.
    [Fact]
    public void FileRunLockReadGuestRootReturnsNullAfterDispose()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        lease.Dispose();

        // Assert
        Assert.Null(lease.ReadGuestRoot());
    }

    // Test kind: true external-boundary test that a cleared lease cannot read a guest root.
    [Fact]
    public void FileRunLockReadGuestRootReturnsNullAfterClear()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using IRunLease lease = gate.Acquire(SelectedId, "run-a", AgentScripts.DefaultGuestRoot);

        // Act
        lease.Clear();

        // Assert
        Assert.Null(lease.ReadGuestRoot());
    }

    // Test kind: true external-boundary test that malformed real records read as null.
    [Theory]
    [InlineData("")]
    [InlineData("guest_root=/var/tmp/custom")]
    [InlineData("not-a-record\n")]
    [InlineData("guest_root=\n")]
    [InlineData("guest_root=/var/tmp/custom\n\n")]
    [InlineData("guest_root=/var/tmp/custom\nextra\n")]
    public void FileRunLockReadGuestRootReturnsNullForAMalformedRecord(string content)
    {
        // Arrange
        using var state = new TestWorkspace();
        var vmDirectory = state.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        File.WriteAllText(Path.Combine(vmDirectory, "run-run-a.lock"), content);
        var gate = new FileRunLock(state.Root);
        using IRunLease lease = gate.AcquireStale(SelectedId, new RunCandidate("run-a", Legacy: false, Active: false))
            ?? throw new InvalidOperationException("the stale record was not acquired");

        // Act
        var read = lease.ReadGuestRoot();

        // Assert
        Assert.Null(read);
    }

    // Test kind: true external-boundary test that an oversized record is rejected by the bounded read.
    [Fact]
    public void FileRunLockReadGuestRootRejectsARecordLargerThanTheBound()
    {
        // Arrange
        using var state = new TestWorkspace();
        var vmDirectory = state.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        File.WriteAllText(Path.Combine(vmDirectory, "run-run-a.lock"), new string('a', 5000));
        var gate = new FileRunLock(state.Root);
        using IRunLease lease = gate.AcquireStale(SelectedId, new RunCandidate("run-a", Legacy: false, Active: false))
            ?? throw new InvalidOperationException("the stale record was not acquired");

        // Act
        var read = lease.ReadGuestRoot();

        // Assert
        Assert.Null(read);
    }

    // Test kind: true external-boundary test that Inspect ignores an empty run-id record beside a valid record.
    [Fact]
    public void FileRunLockInspectIgnoresAnEmptyRunIdRecordBesideAValidRecord()
    {
        // Arrange
        using var state = new TestWorkspace();
        var vmDirectory = state.PathFor($"vm-{SelectedId}");
        Directory.CreateDirectory(vmDirectory);
        var emptyRecord = Path.Combine(vmDirectory, "run-.lock");
        File.WriteAllText(emptyRecord, "guest_root=/var/tmp/custom\n");
        File.WriteAllText(Path.Combine(vmDirectory, "run-run-a.lock"), "guest_root=/var/tmp/custom\n");
        var gate = new FileRunLock(state.Root);

        // Act
        IReadOnlyList<RunCandidate> candidates = gate.Inspect(SelectedId);

        // Assert
        RunCandidate candidate = Assert.Single(candidates);
        Assert.Equal("run-a", candidate.RunId);
        Assert.False(candidate.Legacy);
        Assert.False(candidate.Active);
        Assert.True(File.Exists(emptyRecord));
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
