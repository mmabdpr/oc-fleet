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

    // Test kind: true external-boundary test for the file ownership registry: distinct runs on the
    // same VM coexist and each record is reported active while its handle is held.
    [Fact]
    public void FileRunLockAllowsConcurrentRunsForTheSameVm()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        using var first = gate.Acquire(SelectedId, "run-a");

        // Act
        using var second = gate.Acquire(SelectedId, "run-b");

        // Assert
        Assert.NotNull(second);
        var candidates = gate.Inspect(SelectedId);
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
        using var first = gate.Acquire(SelectedId, "run-a");

        // Act
        var error = Assert.Throws<RunLockHeldException>(() => gate.Acquire(SelectedId, "run-a"));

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
        gate.Acquire(SelectedId, "run-a").Dispose();

        // Act
        var candidates = gate.Inspect(SelectedId);

        // Assert
        var candidate = Assert.Single(candidates);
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
        gate.Acquire(SelectedId, "run-a").Dispose();
        var candidate = Assert.Single(gate.Inspect(SelectedId));

        // Act
        using var lease = gate.AcquireStale(SelectedId, candidate);

        // Assert
        Assert.NotNull(lease);
        var active = Assert.Single(gate.Inspect(SelectedId));
        Assert.True(active.Active);
    }

    // Test kind: true external-boundary test that a second recovery cannot acquire a stale record.
    [Fact]
    public void FileRunLockAcquireStaleReturnsNullWhileAnotherRecoveryHoldsTheRecord()
    {
        // Arrange
        using var state = new TestWorkspace();
        var gate = new FileRunLock(state.Root);
        gate.Acquire(SelectedId, "run-a").Dispose();
        var candidate = Assert.Single(gate.Inspect(SelectedId));
        using var first = gate.AcquireStale(SelectedId, candidate);

        // Act
        var second = gate.AcquireStale(SelectedId, candidate);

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
        var lease = gate.AcquireStale(SelectedId, candidate);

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
        using var first = gate.Acquire(SelectedId, "run-a");
        using var second = gate.Acquire(SelectedId, "run-b");

        // Act
        first.Clear();

        // Assert
        var remaining = Assert.Single(gate.Inspect(SelectedId));
        Assert.Equal("run-b", remaining.RunId);
        Assert.True(remaining.Active);
    }

    // Test kind: true external-boundary test that clearing a record that is already gone is harmless.
    [Fact]
    public void FileRunLockClearIsIdempotent()
    {
        // Arrange
        using var state = new TestWorkspace();
        using var lease = new FileRunLock(state.Root).Acquire(SelectedId, "run-a");
        lease.Clear();

        // Act
        var clear = Record.Exception(lease.Clear);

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
        using var lease = gate.Acquire(SelectedId, "run-a");
        var vmDirectory = state.PathFor($"vm-{SelectedId}");
        File.SetUnixFileMode(vmDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // Act
            var error = Assert.Throws<RunLockUnavailableException>(lease.Clear);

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
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId, "run-a"));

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
        using var first = gate.Acquire(SelectedId, "run-a");

        // Act
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect(SelectedId));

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
            var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId, "run-a"));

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
            var error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect("denied"));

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
            var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId, "run-a"));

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
        var candidate = Assert.Single(gate.Inspect(SelectedId));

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
        var candidate = Assert.Single(gate.Inspect(SelectedId));
        using var lease = gate.AcquireStale(SelectedId, candidate);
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
        var candidate = Assert.Single(gate.Inspect(SelectedId));
        using var lease = gate.AcquireStale(SelectedId, candidate);
        Assert.NotNull(lease);

        // Act
        var candidates = gate.Inspect(SelectedId);

        // Assert
        var active = Assert.Single(candidates);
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
        using var lease = gate.Acquire(SelectedId, "run-a");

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
        var candidates = gate.Inspect(SelectedId);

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
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect(SelectedId));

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
        var candidates = gate.Inspect(SelectedId);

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
            var error = Assert.Throws<RunLockUnavailableException>(() => gate.Inspect(SelectedId));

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
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.AcquireStale(SelectedId, candidate));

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
        var error = Assert.Throws<RunLockUnavailableException>(() => gate.Acquire(SelectedId, runId));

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
        using var own = gate.Acquire(SelectedId, "run-a");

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
        using var own = gate.Acquire(SelectedId, "run-a");
        using var peer = gate.Acquire(SelectedId, "run-b");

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
        using var lease = gate.Acquire("../evil/id", "run-a");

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
        using var first = gate.Acquire(SelectedId, "run-a");

        // Act
        using var second = gate.Acquire("99999999-2222-3333-4444-555555555555", "run-a");

        // Assert
        Assert.NotNull(second);
        Assert.False(gate.HasOtherActiveRuns("99999999-2222-3333-4444-555555555555", "run-a"));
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
