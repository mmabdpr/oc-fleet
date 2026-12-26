using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class CapacityTests
{
    private const long Gigabyte = 1L << 30;

    [Fact]
    public void SizeWeightsAreOrdered()
    {
        Assert.Equal(1, FleetCapacity.Weight(TaskSize.Xs));
        Assert.Equal(1, FleetCapacity.Weight(TaskSize.S));
        Assert.Equal(2, FleetCapacity.Weight(TaskSize.M));
        Assert.Equal(4, FleetCapacity.Weight(TaskSize.L));
    }

    [Fact]
    public void AutoCapacityUsesTheMostConstrainingResource()
    {
        CapacityPlan plan = FleetCapacity.Plan(
            new FleetConfig(),
            Snapshot(cpu: 16, memoryGb: 64, diskGb: 200, files: 1_000),
            []);
        Assert.Equal("auto", plan.Mode);
        Assert.Equal(8, plan.MaxLoad);
        Assert.False(plan.HardBlock);
    }

    [Fact]
    public void OddProcessorCountsRoundTheCpuBudgetUp()
    {
        // macos-latest is a 3-core M1; flooring 3 / 2 to one slot starved two
        // parallel S claims even though the rest of the budget allows two.
        CapacityPlan plan = FleetCapacity.Plan(
            new FleetConfig(),
            Snapshot(cpu: 3, memoryGb: 7, diskGb: 18, files: 1_000),
            []);
        Assert.Equal(2, plan.MaxLoad);
    }

    [Fact]
    public void SmallMachinesAndLargeRepositoriesReduceTheBudget()
    {
        FleetConfig lowMemoryConfig = new FleetConfig();
        CapacitySnapshot lowMemorySnapshot = Snapshot(cpu: 8, memoryGb: 2, diskGb: 100, files: 1_000);
        FleetConfig largeRepoConfig = new FleetConfig();
        CapacitySnapshot largeRepoSnapshot = Snapshot(cpu: 16, memoryGb: 64, diskGb: 200, files: 10_000);
        FleetConfig hugeRepoConfig = new FleetConfig();
        CapacitySnapshot hugeRepoSnapshot = Snapshot(cpu: 16, memoryGb: 64, diskGb: 200, files: 200_000);

        CapacityPlan lowMemory = FleetCapacity.Plan(lowMemoryConfig, lowMemorySnapshot, []);
        CapacityPlan largeRepo = FleetCapacity.Plan(largeRepoConfig, largeRepoSnapshot, []);
        CapacityPlan hugeRepo = FleetCapacity.Plan(hugeRepoConfig, hugeRepoSnapshot, []);

        Assert.Equal(1, lowMemory.MaxLoad);
        Assert.Equal(2, largeRepo.MaxLoad);
        Assert.Equal(1, hugeRepo.MaxLoad);
    }

    [Fact]
    public void CriticalDiskSpacePausesClaims()
    {
        CapacityPlan plan = FleetCapacity.Plan(
            new FleetConfig(),
            Snapshot(cpu: 16, memoryGb: 64, diskGb: 0.5, files: 1_000),
            []);
        Assert.True(plan.HardBlock);
        Assert.Equal(0, plan.MaxLoad);
        Assert.Contains("free disk", plan.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownFactsFallBackConservatively()
    {
        CapacityPlan plan = FleetCapacity.Plan(
            new FleetConfig(),
            new CapacitySnapshot
            {
                ProcessorCount = 1,
                MemoryBytes = -1,
                FreeDiskBytes = -1,
                TrackedFiles = -1,
            },
            []);
        Assert.False(plan.HardBlock);
        Assert.Equal(1, plan.MaxLoad);
        Assert.Contains("unknown", plan.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void FixedWipRemainsAnExplicitEscapeHatch()
    {
        CapacityPlan plan = FleetCapacity.Plan(
            new FleetConfig { Wip = new WipConfig { Doing = 2 } },
            Snapshot(cpu: 16, memoryGb: 64, diskGb: 200, files: 1_000),
            [TaskSize.M, TaskSize.S]);
        Assert.Equal("fixed", plan.Mode);
        Assert.Equal(2, plan.MaxTasks);
        Assert.Equal(2, plan.Load);
        Assert.False(plan.HardBlock);
    }

    private static CapacitySnapshot Snapshot(int cpu, double memoryGb, double diskGb, int files) => new()
    {
        ProcessorCount = cpu,
        MemoryBytes = (long)(memoryGb * Gigabyte),
        FreeDiskBytes = (long)(diskGb * Gigabyte),
        TrackedFiles = files,
    };
}
