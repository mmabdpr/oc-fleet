using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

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
        var plan = FleetCapacity.Plan(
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
        var blocked = PlanFor(Snapshot(16, 64, 0, 1_000));
        Assert.True(blocked.HardBlock);
        Assert.Equal(0, blocked.MaxLoad);
        Assert.Contains("capacity paused", blocked.Reason, StringComparison.Ordinal);
        Assert.Contains("0.00 GB free disk", blocked.Reason, StringComparison.Ordinal);

        var auto = PlanFor(Snapshot(16, 64, 200, 1_000));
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
        var plan = PlanFor(new CapacitySnapshot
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
        var snapshot = Snapshot(16, 64, 200, 1_000);
        var plan = FleetCapacity.Plan(new FleetConfig(), snapshot, [TaskSize.L, TaskSize.M, TaskSize.Xs]);
        Assert.Equal(7, plan.Load);

        var status = plan.ToStatus();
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

    [Fact]
    public void DetectDegradesGracefullyOutsideGit()
    {
        var snapshot = CapacitySnapshot.Detect(_root);

        Assert.Equal(Math.Max(1, Environment.ProcessorCount), snapshot.ProcessorCount);
        Assert.NotEqual(0, snapshot.MemoryBytes);
        Assert.True(snapshot.FreeDiskBytes >= 0);
        Assert.Equal(-1, snapshot.TrackedFiles);
    }

    [Fact]
    public void DetectReturnsMinusOneWhenTheRootIsInvalid()
    {
        var snapshot = CapacitySnapshot.Detect("bad\0root");

        Assert.Equal(-1, snapshot.FreeDiskBytes);
        Assert.Equal(-1, snapshot.TrackedFiles);
    }

    [Fact]
    public void DetectUsesAFreshCacheWhenTheHeadMatches()
    {
        var cachePath = WriteCache(Head: null, files: 42, checkedAt: FleetTime.UtcNow());

        var snapshot = CapacitySnapshot.Detect(_root);

        Assert.Equal(42, snapshot.TrackedFiles);
        Assert.True(File.Exists(cachePath));
    }

    [Fact]
    public void DetectIgnoresCachesWithMismatchedHeadStaleTimeOrBadJson()
    {
        _ = WriteCache(Head: "deadbeef", files: 42, checkedAt: FleetTime.UtcNow());
        Assert.Equal(-1, CapacitySnapshot.Detect(_root).TrackedFiles);

        _ = WriteCache(Head: null, files: 42, checkedAt: "2000-01-01T00:00:00Z");
        Assert.Equal(-1, CapacitySnapshot.Detect(_root).TrackedFiles);

        _ = WriteCache(Head: null, files: 42, checkedAt: "not-a-date");
        Assert.Equal(-1, CapacitySnapshot.Detect(_root).TrackedFiles);

        File.WriteAllText(CachePath(), "{not-json");
        Assert.Equal(-1, CapacitySnapshot.Detect(_root).TrackedFiles);

        File.WriteAllText(CachePath(), "null");
        Assert.Equal(-1, CapacitySnapshot.Detect(_root).TrackedFiles);
    }

    /// <summary>
    /// True external-boundary test: tracked-file detection is defined by git and
    /// the filesystem, so it cannot be exercised without a real repository.
    /// </summary>
    [Fact]
    public void DetectCountsTrackedFilesAndWritesTheCache()
    {
        GitRunner.Ensure(_root, "init", "-q");
        GitRunner.Ensure(_root, "config", "user.email", "capacity@example.test");
        GitRunner.Ensure(_root, "config", "user.name", "Capacity Test");
        File.WriteAllText(Path.Combine(_root, "tracked.txt"), "tracked\n");
        GitRunner.Ensure(_root, "add", "tracked.txt");
        GitRunner.Ensure(_root, "commit", "-q", "-m", "initial");

        var first = CapacitySnapshot.Detect(_root);
        Assert.Equal(1, first.TrackedFiles);
        Assert.True(File.Exists(CachePath()));

        using var document = JsonDocument.Parse(File.ReadAllText(CachePath()));
        Assert.Equal(1, document.RootElement.GetProperty("Files").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("Head").GetString()));

        File.Delete(Path.Combine(_root, "tracked.txt"));
        var second = CapacitySnapshot.Detect(_root);
        Assert.Equal(1, second.TrackedFiles);
    }

    [Fact]
    public void DetectIgnoresCacheWriteFailures()
    {
        GitRunner.Ensure(_root, "init", "-q");
        GitRunner.Ensure(_root, "config", "user.email", "capacity@example.test");
        GitRunner.Ensure(_root, "config", "user.name", "Capacity Test");
        File.WriteAllText(Path.Combine(_root, "tracked.txt"), "tracked\n");
        GitRunner.Ensure(_root, "add", "tracked.txt");
        GitRunner.Ensure(_root, "commit", "-q", "-m", "initial");
        File.WriteAllText(Path.Combine(_root, FleetRoot.FleetDir), "not a directory\n");

        var snapshot = CapacitySnapshot.Detect(_root);

        Assert.Equal(1, snapshot.TrackedFiles);
        Assert.False(Directory.Exists(Path.Combine(_root, FleetRoot.FleetDir)));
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
}
