using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// Unit and boundary tests for capacity detection. Host facts arrive through
/// the internal capacity host port, so drive and memory branches are testable
/// deterministically on every CI operating system.
/// </summary>
public sealed class FleetCapacityTests : IDisposable
{
    private const long Gigabyte = 1L << 30;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-capacity-{Guid.NewGuid():N}");

    public FleetCapacityTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void WeightIsMonotonicAndDefaultsToOne()
    {
        Assert.Equal(1, FleetCapacity.Weight(TaskSize.Xs));
        Assert.Equal(1, FleetCapacity.Weight(TaskSize.S));
        Assert.Equal(2, FleetCapacity.Weight(TaskSize.M));
        Assert.Equal(4, FleetCapacity.Weight(TaskSize.L));
        Assert.Equal(1, FleetCapacity.Weight((TaskSize)99));
    }

    [Fact]
    public void FixedWipWinsOverDetectedResources()
    {
        CapacityPlan plan = FleetCapacity.Plan(
            new FleetConfig { Wip = new WipConfig { Doing = 3 } },
            Snapshot(16, 64, 200, 1_000),
            [TaskSize.L, TaskSize.S]);

        Assert.Equal("fixed", plan.Mode);
        Assert.Equal(3, plan.MaxTasks);
        Assert.Equal(3, plan.MaxLoad);
        Assert.Equal(2, plan.Load);
        Assert.False(plan.HardBlock);
        Assert.Contains("fixed WIP cap of 3", plan.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoCapacityClampsCpuAndCoversEveryMemoryBand()
    {
        Assert.Equal(1, PlanFor(Snapshot(1, 64, 200, 1_000)).MaxLoad);
        Assert.Equal(2, PlanFor(Snapshot(4, 64, 200, 1_000)).MaxLoad);
        Assert.Equal(4, PlanFor(Snapshot(8, 64, 200, 1_000)).MaxLoad);
        Assert.Equal(8, PlanFor(Snapshot(32, 64, 200, 1_000)).MaxLoad);

        Assert.Equal(1, PlanFor(Snapshot(16, 3, 200, 1_000)).MaxLoad);
        Assert.Equal(2, PlanFor(Snapshot(16, 6, 200, 1_000)).MaxLoad);
        Assert.Equal(4, PlanFor(Snapshot(16, 12, 200, 1_000)).MaxLoad);
        Assert.Equal(8, PlanFor(Snapshot(16, 16, 200, 1_000)).MaxLoad);
        Assert.Equal(8, PlanFor(new CapacitySnapshot
        {
            ProcessorCount = 16,
            MemoryBytes = 0,
            FreeDiskBytes = 200 * Gigabyte,
            TrackedFiles = 1_000,
        }).MaxLoad);
    }

    [Fact]
    public void AutoCapacityCoversEveryDiskBand()
    {
        Assert.True(PlanFor(Snapshot(16, 64, 0.5, 1_000)).HardBlock);
        Assert.Equal(1, PlanFor(Snapshot(16, 64, 1, 1_000)).MaxLoad);
        Assert.Equal(2, PlanFor(Snapshot(16, 64, 10, 1_000)).MaxLoad);
        Assert.Equal(8, PlanFor(Snapshot(16, 64, 30, 1_000)).MaxLoad);
        Assert.Equal(8, PlanFor(new CapacitySnapshot
        {
            ProcessorCount = 16,
            MemoryBytes = 64 * Gigabyte,
            FreeDiskBytes = -1,
            TrackedFiles = 1_000,
        }).MaxLoad);
    }

    [Fact]
    public void AutoCapacityCoversEveryRepositoryBand()
    {
        Assert.Equal(8, PlanFor(Snapshot(16, 64, 200, 1_000)).MaxLoad);
        Assert.Equal(2, PlanFor(Snapshot(16, 64, 200, 10_000)).MaxLoad);
        Assert.Equal(1, PlanFor(Snapshot(16, 64, 200, 50_000)).MaxLoad);
        Assert.Equal(8, PlanFor(new CapacitySnapshot
        {
            ProcessorCount = 16,
            MemoryBytes = 64 * Gigabyte,
            FreeDiskBytes = 200 * Gigabyte,
            TrackedFiles = -1,
        }).MaxLoad);
    }

    [Fact]
    public void HardBlockOnlyHappensWhenDiskCapacityIsZero()
    {
        CapacitySnapshot blockedSnapshot = Snapshot(16, 64, 0, 1_000);
        CapacitySnapshot autoSnapshot = Snapshot(16, 64, 200, 1_000);
        CapacityPlan blocked = PlanFor(blockedSnapshot);
        CapacityPlan auto = PlanFor(autoSnapshot);

        Assert.True(blocked.HardBlock);
        Assert.Equal(0, blocked.MaxLoad);
        Assert.Contains("capacity paused", blocked.Reason, StringComparison.Ordinal);
        Assert.Contains("0.00 GB free disk", blocked.Reason, StringComparison.Ordinal);
        Assert.False(auto.HardBlock);
        Assert.Equal("auto", auto.Mode);
        Assert.Equal(8, auto.MaxLoad);
        Assert.Contains("auto capacity 8", auto.Reason, StringComparison.Ordinal);
        Assert.Contains("16 cpu", auto.Reason, StringComparison.Ordinal);
        Assert.Contains("64.0 GB RAM", auto.Reason, StringComparison.Ordinal);
        Assert.Contains("200.0 GB free disk", auto.Reason, StringComparison.Ordinal);
        Assert.Contains("1,000 tracked files", auto.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownFactsAreNamedInTheReason()
    {
        CapacityPlan plan = PlanFor(new CapacitySnapshot
        {
            ProcessorCount = 16,
            MemoryBytes = -1,
            FreeDiskBytes = -1,
            TrackedFiles = -1,
        });

        Assert.Equal(8, plan.MaxLoad);
        Assert.Contains("RAM unknown", plan.Reason, StringComparison.Ordinal);
        Assert.Contains("free disk unknown", plan.Reason, StringComparison.Ordinal);
        Assert.Contains("repo size unknown", plan.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void PlanExposesLoadAndStatusProjection()
    {
        CapacitySnapshot snapshot = Snapshot(16, 64, 200, 1_000);
        CapacityPlan plan = FleetCapacity.Plan(new FleetConfig(), snapshot, [TaskSize.L, TaskSize.M, TaskSize.Xs]);
        CapacityStatus status = plan.ToStatus();

        Assert.Equal(7, plan.Load);
        Assert.Equal(plan.Mode, status.Mode);
        Assert.Equal(plan.MaxTasks, status.MaxTasks);
        Assert.Equal(plan.MaxLoad, status.MaxLoad);
        Assert.Equal(plan.Load, status.Load);
        Assert.Equal(plan.HardBlock, status.HardBlock);
        Assert.Equal(plan.Reason, status.Reason);
        Assert.Equal(snapshot.ProcessorCount, status.ProcessorCount);
        Assert.Equal(snapshot.MemoryBytes, status.MemoryBytes);
        Assert.Equal(snapshot.FreeDiskBytes, status.FreeDiskBytes);
        Assert.Equal(snapshot.TrackedFiles, status.TrackedFiles);
    }

    // External-boundary integration test: a broken .git marker makes git fail
    // deterministically even when the temp directory happens to live inside
    // another repository, so the tracked-file fallback does not depend on TMPDIR.
    [Fact]
    public void DetectDegradesGracefullyWhenGitFails()
    {
        File.WriteAllText(Path.Combine(_root, ".git"), "not a git directory\n");

        var snapshot = CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());

        Assert.Equal(Math.Max(1, Environment.ProcessorCount), snapshot.ProcessorCount);
        Assert.NotEqual(0, snapshot.MemoryBytes);
        Assert.True(snapshot.FreeDiskBytes >= 0);
        Assert.Equal(-1, snapshot.TrackedFiles);
    }

    /// <summary>
    /// True external-boundary integration test: the production host adapter must
    /// report the real GC memory and the real free space of the volume that
    /// contains the root. Free space can move while the test runs, so the
    /// snapshot must stay near the DriveInfo readings taken around Detect.
    /// </summary>
    [Fact]
    public void DetectMapsRealMemoryAndDriveFreeSpace()
    {
        const long slack = 256L * 1024 * 1024;
        // DetectFreeDisk picks the longest matching mount, which is not always
        // Path.GetPathRoot(root) when the temp directory sits on its own volume.
        DriveInfo drive = LongestMatchingDrive(_root);
        var freeBefore = drive.AvailableFreeSpace;

        var snapshot = CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());

        var freeAfter = drive.AvailableFreeSpace;
        Assert.True(
            snapshot.MemoryBytes > 0,
            $"expected positive memory, got {snapshot.MemoryBytes}");
        // Without this guard a volume with under 256 MiB free makes the lower
        // bound negative, so a failed (-1) detection would fall inside the range.
        Assert.True(
            snapshot.FreeDiskBytes > 0,
            $"expected detected free disk space, got {snapshot.FreeDiskBytes}");
        Assert.InRange(
            snapshot.FreeDiskBytes,
            Math.Min(freeBefore, freeAfter) - slack,
            Math.Max(freeBefore, freeAfter) + slack);
    }

    [Fact]
    public void DetectReturnsMinusOneWhenTheRootIsInvalid()
    {
        var snapshot = CapacitySnapshot.Detect("bad\0root", new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());

        Assert.Equal(-1, snapshot.FreeDiskBytes);
        Assert.Equal(-1, snapshot.TrackedFiles);
    }

    [Fact]
    public void DetectUsesAFreshCacheWhenTheHeadMatches()
    {
        var cachePath = WriteCache(Head: null, files: 42, checkedAt: FleetTime.Format(DateTimeOffset.UtcNow));

        var snapshot = CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());

        Assert.Equal(42, snapshot.TrackedFiles);
        Assert.True(File.Exists(cachePath));
    }

    [Fact]
    public void DetectIgnoresCachesWithMismatchedHeadStaleTimeOrBadJson()
    {
        _ = WriteCache(Head: "deadbeef", files: 42, checkedAt: FleetTime.Format(DateTimeOffset.UtcNow));
        Assert.Equal(-1, CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real()).TrackedFiles);

        _ = WriteCache(Head: null, files: 42, checkedAt: "2000-01-01T00:00:00Z");
        Assert.Equal(-1, CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real()).TrackedFiles);

        _ = WriteCache(Head: null, files: 42, checkedAt: "not-a-date");
        Assert.Equal(-1, CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real()).TrackedFiles);

        File.WriteAllText(CachePath(), "{not-json");
        Assert.Equal(-1, CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real()).TrackedFiles);

        File.WriteAllText(CachePath(), "null");
        Assert.Equal(-1, CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real()).TrackedFiles);
    }

    /// <summary>
    /// True external-boundary test: tracked-file detection is defined by git and
    /// the filesystem, so it cannot be exercised without a real repository.
    /// </summary>
    [Fact]
    public void DetectCountsTrackedFilesAndWritesTheCache()
    {
        GitRunner.Ensure(_root, "init", "-q", "--initial-branch=main");
        GitRunner.Ensure(_root, "config", "user.email", "capacity@example.test");
        GitRunner.Ensure(_root, "config", "user.name", "Capacity Test");
        GitRunner.Ensure(_root, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_root, "tracked.txt"), "tracked\n");
        GitRunner.Ensure(_root, "add", "tracked.txt");
        GitRunner.Ensure(_root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");

        var first = CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());
        Assert.Equal(1, first.TrackedFiles);
        Assert.True(File.Exists(CachePath()));

        using var document = JsonDocument.Parse(File.ReadAllText(CachePath()));
        Assert.Equal(1, document.RootElement.GetProperty("Files").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("Head").GetString()));

        File.Delete(Path.Combine(_root, "tracked.txt"));
        var second = CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());
        Assert.Equal(1, second.TrackedFiles);
    }

    [Fact]
    public void DetectIgnoresCacheWriteFailures()
    {
        GitRunner.Ensure(_root, "init", "-q", "--initial-branch=main");
        GitRunner.Ensure(_root, "config", "user.email", "capacity@example.test");
        GitRunner.Ensure(_root, "config", "user.name", "Capacity Test");
        GitRunner.Ensure(_root, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_root, "tracked.txt"), "tracked\n");
        GitRunner.Ensure(_root, "add", "tracked.txt");
        GitRunner.Ensure(_root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
        File.WriteAllText(Path.Combine(_root, FleetRoot.FleetDir), "not a directory\n");

        var snapshot = CapacitySnapshot.Detect(_root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real());

        Assert.Equal(1, snapshot.TrackedFiles);
        Assert.False(Directory.Exists(Path.Combine(_root, FleetRoot.FleetDir)));
    }

    // State-based unit test: out-of-range sizes still weigh one.
    [Fact]
    public void UnknownTaskSizeWeighsOne()
    {
        Assert.Equal(1, FleetCapacity.Weight((TaskSize)int.MaxValue));
    }

    // State-based unit test: memory bands drive the ceiling.
    [Theory]
    [InlineData(-1, 8)]
    [InlineData(0, 8)]
    [InlineData(3, 1)]
    [InlineData(7, 2)]
    [InlineData(15, 4)]
    [InlineData(16, 8)]
    public void MemoryBandsMapToBudget(double memoryGb, int expected)
    {
        CapacityPlan plan = FleetCapacity.Plan(
            new FleetConfig(),
            Snapshot(cpu: 16, memoryGb: memoryGb, diskGb: 200, files: 1_000),
            []);

        Assert.Equal(expected, plan.MaxLoad);
    }

    // State-based unit test: disk bands drive the ceiling, including pause.
    [Theory]
    [InlineData(-1, 8)]
    [InlineData(0, 0)]
    [InlineData(0.5, 0)]
    [InlineData(5, 1)]
    [InlineData(20, 2)]
    [InlineData(30, 8)]
    public void DiskBandsMapToBudget(double diskGb, int expected)
    {
        CapacityPlan plan = FleetCapacity.Plan(
            new FleetConfig(),
            Snapshot(cpu: 16, memoryGb: 64, diskGb: diskGb, files: 1_000),
            []);

        Assert.Equal(expected, plan.MaxLoad);
    }

    // Collaboration test: detection composes the host port with the tracked-file probe.
    [Fact]
    public void DetectUsesHostMemoryAndDegradesOutsideARepository()
    {
        using var root = new TempDirectory();
        var driveRoot = Path.GetPathRoot(root.Root)!;

        var unknown = CapacitySnapshot.Detect(root.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), new FakeCapacityHost
        {
            TotalAvailableMemoryBytes = 0,
            Drives = [new FakeCapacityDrive(isReady: true, driveRoot, 10 * Gigabyte)],
        });
        Assert.Equal(-1, unknown.MemoryBytes);
        Assert.Equal(10 * Gigabyte, unknown.FreeDiskBytes);
        Assert.Equal(-1, unknown.TrackedFiles);

        var known = CapacitySnapshot.Detect(root.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), new FakeCapacityHost
        {
            TotalAvailableMemoryBytes = 12 * Gigabyte,
            Drives = [new FakeCapacityDrive(isReady: true, driveRoot, 20 * Gigabyte)],
        });
        Assert.Equal(12 * Gigabyte, known.MemoryBytes);
        Assert.Equal(20 * Gigabyte, known.FreeDiskBytes);
    }

    // State-based unit test: unready and unrelated drives are skipped.
    [Fact]
    public void DetectFreeDiskSkipsUnreadyAndUnrelatedDrives()
    {
        var root = UniqueRoot("capacity");
        var driveRoot = Path.GetPathRoot(root)!;
        var host = new FakeCapacityHost
        {
            Drives =
            [
                new FakeCapacityDrive(isReady: false, driveRoot, 111),
                new FakeCapacityDrive(isReady: true, Path.Combine(driveRoot, "elsewhere"), 222),
                new FakeCapacityDrive(isReady: true, driveRoot, 333),
            ],
        };

        Assert.Equal(333, CapacitySnapshot.DetectFreeDisk(root, host));
    }

    // State-based unit test: the longest matching drive root wins.
    [Fact]
    public void DetectFreeDiskPrefersTheLongestMatchingRoot()
    {
        var root = UniqueRoot("capacity");
        var driveRoot = Path.GetPathRoot(root)!;
        var host = new FakeCapacityHost
        {
            Drives =
            [
                new FakeCapacityDrive(isReady: true, driveRoot, 111),
                new FakeCapacityDrive(isReady: true, Path.GetDirectoryName(root)!, 222),
                new FakeCapacityDrive(isReady: true, root, 333),
                new FakeCapacityDrive(isReady: true, driveRoot, 444),
            ],
        };

        Assert.Equal(333, CapacitySnapshot.DetectFreeDisk(root, host));
    }

    // State-based unit test: no matching or no reported drive means unknown.
    [Fact]
    public void DetectFreeDiskReportsUnknownWithoutAMatchingDrive()
    {
        var root = UniqueRoot("capacity");
        var driveRoot = Path.GetPathRoot(root)!;
        var unmatched = new FakeCapacityHost
        {
            Drives = [new FakeCapacityDrive(isReady: true, Path.Combine(driveRoot, "elsewhere"), 5)],
        };

        Assert.Equal(-1, CapacitySnapshot.DetectFreeDisk(root, unmatched));
        Assert.Equal(-1, CapacitySnapshot.DetectFreeDisk(root, new FakeCapacityHost()));
    }

    // State-based unit test: Windows drive roots compare without case.
    [Fact]
    public void DetectFreeDiskMatchesCaseInsensitivelyOnWindows()
    {
        var root = UniqueRoot("capacity");
        var host = new FakeCapacityHost
        {
            IsWindows = true,
            Drives = [new FakeCapacityDrive(isReady: true, root.ToUpperInvariant(), 42)],
        };

        Assert.Equal(42, CapacitySnapshot.DetectFreeDisk(root, host));
    }

    // State-based unit test: every drive failure the policy tolerates maps to unknown.
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(NotSupportedException))]
    public void DetectFreeDiskFallsBackWhenDriveFactsThrow(Type exceptionType)
    {
        var root = UniqueRoot("capacity");
        var error = (Exception)Activator.CreateInstance(exceptionType)!;

        Assert.Equal(-1, CapacitySnapshot.DetectFreeDisk(root, new ThrowingCapacityHost(error)));
    }

    // State-based unit test: free space is read lazily for the selected drive,
    // so an IOException from that drive degrades to unknown.
    [Fact]
    public void DetectFreeDiskFallsBackWhenTheSelectedDriveThrows()
    {
        var root = UniqueRoot("capacity");
        var host = new FakeCapacityHost
        {
            Drives = [new ThrowingCapacityDrive(Path.GetPathRoot(root)!)],
        };

        Assert.Equal(-1, CapacitySnapshot.DetectFreeDisk(root, host));
    }

    // State-based unit test: unexpected drive failures still surface.
    [Fact]
    public void DetectFreeDiskDoesNotSwallowUnexpectedFailures()
    {
        var root = UniqueRoot("capacity");
        var error = new InvalidOperationException("unexpected");

        Assert.Throws<InvalidOperationException>(
            () => CapacitySnapshot.DetectFreeDisk(root, new ThrowingCapacityHost(error)));
    }

    // External-boundary integration test: a fresh cache matching HEAD is trusted.
    [Fact]
    public void FreshCacheMatchingHeadSkipsGitListing()
    {
        using var repo = new CapacityRepo();
        repo.WriteCache(CapacityRepo.CacheJson(repo.Head, 999, FleetTime.Format(DateTimeOffset.UtcNow)));

        var snapshot = CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root));

        Assert.Equal(999, snapshot.TrackedFiles);
    }

    // External-boundary integration test: a cache from another HEAD is ignored.
    [Fact]
    public void CacheWithDifferentHeadIsIgnored()
    {
        using var repo = new CapacityRepo();
        repo.WriteCache(CapacityRepo.CacheJson("0000000", 999, FleetTime.Format(DateTimeOffset.UtcNow)));

        Assert.Equal(1, CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root)).TrackedFiles);
    }

    // External-boundary integration test: an unparsable timestamp is ignored.
    [Fact]
    public void CacheWithInvalidTimestampIsIgnored()
    {
        using var repo = new CapacityRepo();
        repo.WriteCache(CapacityRepo.CacheJson(repo.Head, 999, "not-a-timestamp"));

        Assert.Equal(1, CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root)).TrackedFiles);
    }

    // External-boundary integration test: a stale cache is ignored.
    [Fact]
    public void CacheOlderThanTenMinutesIsIgnored()
    {
        using var repo = new CapacityRepo();
        var stale = FleetTime.Format(DateTimeOffset.UtcNow.AddMinutes(-11));
        repo.WriteCache(CapacityRepo.CacheJson(repo.Head, 999, stale));

        Assert.Equal(1, CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root)).TrackedFiles);
    }

    // External-boundary integration test: a JSON null cache is ignored.
    [Fact]
    public void NullCacheIsIgnored()
    {
        using var repo = new CapacityRepo();
        repo.WriteCache("null");

        Assert.Equal(1, CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root)).TrackedFiles);
    }

    // External-boundary integration test: malformed cache JSON is ignored.
    [Fact]
    public void MalformedCacheIsIgnored()
    {
        using var repo = new CapacityRepo();
        repo.WriteCache("{");

        Assert.Equal(1, CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root)).TrackedFiles);
    }

    // External-boundary integration test: an unreadable cache falls back to git.
    [Fact]
    public void LockedCacheIsTreatedAsMissing()
    {
        using var repo = new CapacityRepo();
        repo.WriteCache(CapacityRepo.CacheJson(repo.Head, 999, FleetTime.Format(DateTimeOffset.UtcNow)));
        using var holder = new FileStream(repo.CachePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Equal(1, CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root)).TrackedFiles);
    }

    // External-boundary integration test: a cache directory blocked by a file is tolerated.
    [Fact]
    public void CacheBlockedByAFileDoesNotStopDetection()
    {
        using var repo = new CapacityRepo();
        Directory.CreateDirectory(Path.Combine(repo.Root, FleetRoot.FleetDir));
        File.WriteAllText(Path.Combine(repo.Root, FleetRoot.FleetDir, "cache"), "blocking file");

        Assert.Equal(1, CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root)).TrackedFiles);
    }

    // External-boundary integration test: a read-only cache file is tolerated.
    [Fact]
    public void ReadOnlyCacheFileDoesNotStopDetection()
    {
        using var repo = new CapacityRepo();
        repo.WriteCache("{");
        File.SetAttributes(repo.CachePath, FileAttributes.ReadOnly);
        try
        {
            Assert.Equal(1, CapacitySnapshot.Detect(repo.Root, new SystemGitProbe(), TestFiles.FileSystem, TestClocks.Real(), HostFor(repo.Root)).TrackedFiles);
        }
        finally
        {
            File.SetAttributes(repo.CachePath, FileAttributes.Normal);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CapacityPlan PlanFor(CapacitySnapshot snapshot) =>
        FleetCapacity.Plan(new FleetConfig(), snapshot, []);

    private static CapacitySnapshot Snapshot(int cpu, double memoryGb, double diskGb, int files) => new()
    {
        ProcessorCount = cpu,
        MemoryBytes = memoryGb < 0 ? -1 : (long)(memoryGb * Gigabyte),
        FreeDiskBytes = diskGb < 0 ? -1 : (long)(diskGb * Gigabyte),
        TrackedFiles = files,
    };

    private string CachePath() => Path.Combine(_root, FleetRoot.FleetDir, "cache", "repo-scale.json");

    private string WriteCache(string? Head, int files, string checkedAt)
    {
        var path = CachePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(new { Head, Files = files, CheckedAt = checkedAt }));
        return path;
    }

    private static FakeCapacityHost HostFor(string root) => new()
    {
        TotalAvailableMemoryBytes = 8 * Gigabyte,
        Drives = [new FakeCapacityDrive(isReady: true, Path.GetPathRoot(root)!, 50 * Gigabyte)],
    };

    private static string UniqueRoot(string name) =>
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "oc-fleet-" + name + "-" + Guid.NewGuid().ToString("N")));

    // Mirrors the production longest-prefix mount selection so the expected
    // drive matches DetectFreeDisk even on hosts with split mount points.
    private static DriveInfo LongestMatchingDrive(string root)
    {
        var fullRoot = Path.GetFullPath(root);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return DriveInfo.GetDrives()
            .Where(drive => drive.IsReady
                && fullRoot.StartsWith(drive.RootDirectory.FullName, comparison))
            .OrderByDescending(drive => drive.RootDirectory.FullName.Length)
            .First();
    }

    private sealed class FakeCapacityHost : ICapacityHost
    {
        public long TotalAvailableMemoryBytes { get; init; }

        public bool IsWindows { get; init; }

        public IReadOnlyList<ICapacityDrive> Drives { get; init; } = [];

        public IReadOnlyList<ICapacityDrive> GetDrives() => Drives;
    }

    private sealed class ThrowingCapacityHost(Exception error) : ICapacityHost
    {
        public long TotalAvailableMemoryBytes => 8 * Gigabyte;

        public bool IsWindows => false;

        public IReadOnlyList<ICapacityDrive> GetDrives() => throw error;
    }

    private sealed class FakeCapacityDrive(bool isReady, string rootPath, long availableFreeSpace) : ICapacityDrive
    {
        public bool IsReady => isReady;

        public string RootPath => rootPath;

        public long AvailableFreeSpace => availableFreeSpace;
    }

    private sealed class ThrowingCapacityDrive(string rootPath) : ICapacityDrive
    {
        public bool IsReady => true;

        public string RootPath => rootPath;

        public long AvailableFreeSpace => throw new IOException("drive free space failed");
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-capacity-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }

    private sealed class CapacityRepo : IDisposable
    {
        public CapacityRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-capacity-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "test\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            Head = GitRunner.Out(Root, ["rev-parse", "HEAD"])!;
            CacheDirectory = Path.Combine(Root, FleetRoot.FleetDir, "cache");
            CachePath = Path.Combine(CacheDirectory, "repo-scale.json");
        }

        public string Root { get; }

        public string Head { get; }

        public string CacheDirectory { get; }

        public string CachePath { get; }

        public static string CacheJson(string head, int files, string checkedAt) =>
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["Head"] = head,
                ["Files"] = files,
                ["CheckedAt"] = checkedAt,
            });

        public void WriteCache(string content)
        {
            Directory.CreateDirectory(CacheDirectory);
            File.WriteAllText(CachePath, content);
        }

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }
}
