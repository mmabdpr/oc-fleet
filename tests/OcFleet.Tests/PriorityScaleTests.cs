using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the deterministic priority rescaling rule.
/// </summary>
public sealed class PriorityScaleTests
{
    private const string SameTime = "2026-01-01T00:00:00Z";

    [Fact]
    public void RescaleRejectsNullExistingEntries()
    {
        // Arrange
        IReadOnlyList<PriorityScaleEntry> existing = null!;

        // Act
        Exception exception = Record.Exception(() => PriorityScale.Rescale(90, existing));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(50, 50)]
    [InlineData(100, 100)]
    [InlineData(150, 100)]
    public void ClampKeepsPriorityWithinBounds(int input, int expected)
    {
        // Arrange
        var priority = input;

        // Act
        var clamped = PriorityScale.Clamp(priority);

        // Assert
        Assert.Equal(expected, clamped);
    }

    [Theory]
    [InlineData(79, false)]
    [InlineData(80, true)]
    [InlineData(150, true)]
    [InlineData(-1, false)]
    public void HighPriorityThresholdIsInclusive(int priority, bool expected)
    {
        // Arrange
        var value = priority;

        // Act
        var isHigh = PriorityScale.IsHighPriority(value);

        // Assert
        Assert.Equal(expected, isHigh);
    }

    [Fact]
    public void ScaleConstantsMatchThePublishedBounds()
    {
        Assert.Equal(0, PriorityScale.Min);
        Assert.Equal(100, PriorityScale.Max);
        Assert.Equal(50, PriorityScale.Default);
        Assert.Equal(80, PriorityScale.HighPriorityThreshold);
    }

    [Fact]
    public void EmptyExistingListRescalesToNoPriorities()
    {
        // Arrange
        PriorityScaleEntry[] existing = [];

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(90, existing);

        // Assert
        Assert.Equal(90, result.TargetPriority);
        Assert.Empty(result.Priorities);
    }

    [Theory]
    [InlineData(50, new[] { 70, 50, 120, -5 }, new[] { 70, 50, 100, 0 })]
    [InlineData(0, new[] { 50, 50 }, new[] { 50, 50 })]
    public void LowTargetLeavesExistingTasksUnchangedWithinBounds(
        int target,
        int[] existingPriorities,
        int[] expectedPriorities)
    {
        // Arrange
        PriorityScaleEntry[] existing = Entries(existingPriorities);

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(target, existing);

        // Assert
        Assert.Equal(PriorityScale.Clamp(target), result.TargetPriority);
        Assert.Equal(expectedPriorities, existing.Select(entry => result.Priorities[entry.Id]));
        Assert.Equal(existingPriorities.Length, result.Priorities.Count);
    }

    [Fact]
    public void HighTargetWithFreeTargetSlotLeavesLowerTasksUnchanged()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            Entry("A", 60),
            Entry("B", 50),
            Entry("C", 40),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(90, existing);

        // Assert
        Assert.Equal([60, 50, 40], existing.Select(entry => result.Priorities[entry.Id]));
    }

    [Fact]
    public void HighTargetShiftsOnlyTheOccupiedBlockAndStopsAtFirstGap()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            Entry("A", 80),
            Entry("B", 79),
            Entry("C", 78),
            Entry("D", 75),
            Entry("E", 60),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(80, existing);

        // Assert
        Assert.Equal(80, result.TargetPriority);
        Assert.Equal([79, 78, 77, 75, 60], existing.Select(entry => result.Priorities[entry.Id]));
    }

    [Fact]
    public void HighTargetSeparatesTiesDeterministicallyByCreatedAtThenId()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            new PriorityScaleEntry("tie-later", 70, "2026-01-02T00:00:00Z"),
            new PriorityScaleEntry("tie-b", 70, SameTime),
            new PriorityScaleEntry("tie-a", 70, SameTime),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(80, existing);

        // Assert
        Assert.Equal(70, result.Priorities["tie-a"]);
        Assert.Equal(69, result.Priorities["tie-b"]);
        Assert.Equal(68, result.Priorities["tie-later"]);
    }

    [Fact]
    public void HighTargetSeparatesExistingTiesDownwardFromTheirOriginalValue()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            Entry("earlier", 60),
            Entry("later", 60),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(100, existing);

        // Assert
        Assert.Equal(60, result.Priorities["earlier"]);
        Assert.Equal(59, result.Priorities["later"]);
    }

    [Fact]
    public void HighTargetAllocatesAboveTargetTopDownWithoutRaisingOrReordering()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            new PriorityScaleEntry("Y1", 99, "2026-01-01T00:00:00Z"),
            new PriorityScaleEntry("Y2", 99, "2026-01-02T00:00:00Z"),
            new PriorityScaleEntry("Y3", 99, "2026-01-03T00:00:00Z"),
            new PriorityScaleEntry("X", 100, "2026-01-04T00:00:00Z"),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(80, existing);

        // Assert
        Assert.Equal(100, result.Priorities["X"]);
        Assert.Equal(99, result.Priorities["Y1"]);
        Assert.Equal(98, result.Priorities["Y2"]);
        Assert.Equal(97, result.Priorities["Y3"]);
        Assert.All(result.Priorities.Values, value => Assert.InRange(value, 0, 100));
        Assert.True(result.Priorities["X"] > result.Priorities["Y1"]);
        Assert.True(result.Priorities["Y1"] > result.Priorities["Y2"]);
        Assert.True(result.Priorities["Y2"] > result.Priorities["Y3"]);
    }

    [Fact]
    public void HighTargetKeepsAboveTargetGapsAndShiftsOnlyTheOccupiedBlock()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            Entry("A", 80),
            Entry("B", 100),
            Entry("C", 90),
            Entry("D", 95),
            Entry("E", 91),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(90, existing);

        // Assert
        Assert.Equal(90, result.TargetPriority);
        Assert.Equal([100, 95, 91, 89, 80], new[]
        {
            result.Priorities["B"],
            result.Priorities["D"],
            result.Priorities["E"],
            result.Priorities["C"],
            result.Priorities["A"],
        });
        Assert.True(result.Priorities["E"] > result.TargetPriority);
        Assert.True(result.TargetPriority > result.Priorities["C"]);
        Assert.True(result.Priorities["C"] > result.Priorities["A"]);
    }

    [Fact]
    public void AboveTargetTiesAreSeparatedWhenHeadroomExists()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            Entry("later", 100),
            Entry("earlier", 100),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(95, existing);

        // Assert
        Assert.Equal(100, result.Priorities["earlier"]);
        Assert.Equal(99, result.Priorities["later"]);
        Assert.Equal(95, result.TargetPriority);
        Assert.Single(result.Priorities.Values, 100);
        Assert.All(result.Priorities.Values, value => Assert.True(value > result.TargetPriority));
    }

    [Fact]
    public void AboveTargetTiesPreserveOrderWhenNoHeadroomExists()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            new PriorityScaleEntry("older", 100, "2026-01-01T00:00:00Z"),
            new PriorityScaleEntry("middle", 100, "2026-01-02T00:00:00Z"),
            new PriorityScaleEntry("newer", 100, "2026-01-03T00:00:00Z"),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(99, existing);

        // Assert
        Assert.Equal(100, result.Priorities["older"]);
        Assert.Equal(100, result.Priorities["middle"]);
        Assert.Equal(100, result.Priorities["newer"]);
    }

    [Fact]
    public void AboveTargetTieOverflowKeepsRoomForDistinctLowerAboveTargetGroups()
    {
        // Arrange
        var existing = new List<PriorityScaleEntry>();
        for (var index = 0; index < 10; index++)
        {
            existing.Add(new PriorityScaleEntry(
                $"T-{index + 1:0000}",
                100,
                $"2026-01-{index + 1:00}T00:00:00Z"));
        }

        existing.Add(new PriorityScaleEntry("Z-0099", 99, "2026-02-01T00:00:00Z"));

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(90, existing);

        // Assert
        Assert.Equal(91, result.Priorities["Z-0099"]);
        Assert.Equal(100, result.Priorities["T-0001"]);
        Assert.Equal(92, result.Priorities["T-0009"]);
        Assert.Equal(92, result.Priorities["T-0010"]);
        Assert.All(result.Priorities.Values, value => Assert.True(value > result.TargetPriority));
        Assert.Single(result.Priorities.Values, 100);
    }

    [Fact]
    public void MaxTargetProducesNoDuplicateMaximum()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            Entry("A", 100),
            Entry("B", 100),
            Entry("C", 90),
            Entry("D", 0),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(100, existing);

        // Assert
        Assert.Equal(100, result.TargetPriority);
        Assert.Equal([99, 98, 90, 0], new[]
        {
            result.Priorities["A"],
            result.Priorities["B"],
            result.Priorities["C"],
            result.Priorities["D"],
        });
        Assert.DoesNotContain(100, result.Priorities.Values);
        Assert.Single(result.Priorities.Values, 99);
        Assert.All(result.Priorities.Values, value => Assert.InRange(value, 0, 100));
    }

    [Fact]
    public void LowSaturationKeepsDistinctPrioritiesAndOrderAtZero()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            new PriorityScaleEntry("A", 1, "2026-01-02T00:00:00Z"),
            new PriorityScaleEntry("B", 0, "2026-01-01T00:00:00Z"),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(80, existing);

        // Assert
        Assert.Equal(1, result.Priorities["A"]);
        Assert.Equal(0, result.Priorities["B"]);
        Assert.True(result.Priorities["A"] > result.Priorities["B"]);
    }

    [Fact]
    public void LowSaturationReservesSlotsForDistinctLowerGroups()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            new PriorityScaleEntry("T-0001", 2, "2026-01-01T00:00:00Z"),
            new PriorityScaleEntry("T-0002", 1, "2026-01-02T00:00:00Z"),
            new PriorityScaleEntry("T-0003", 1, "2026-01-03T00:00:00Z"),
            new PriorityScaleEntry("T-0004", 0, "2026-01-01T00:00:00Z"),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(80, existing);

        // Assert
        Assert.Equal([2, 1, 1, 0], existing.Select(entry => result.Priorities[entry.Id]));
    }

    [Fact]
    public void AllTiesAtZeroStayTiedInDeterministicOrder()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            new PriorityScaleEntry("older", 0, "2026-01-01T00:00:00Z"),
            new PriorityScaleEntry("middle", 0, "2026-01-02T00:00:00Z"),
            new PriorityScaleEntry("newer", 0, "2026-01-03T00:00:00Z"),
        };

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(80, existing);

        // Assert
        Assert.All(existing, entry => Assert.Equal(0, result.Priorities[entry.Id]));
    }

    [Fact]
    public void FullLowScaleClampsAtZeroWithoutReordering()
    {
        // Arrange
        PriorityScaleEntry[] existing = Enumerable.Range(0, 81)
            .Select(index => Entry($"T-{index + 1:0000}", 80 - index))
            .ToArray();

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(80, existing);

        // Assert
        Assert.Equal(81, result.Priorities.Count);
        Assert.Equal(79, result.Priorities["T-0001"]);
        Assert.Equal(0, result.Priorities["T-0080"]);
        Assert.Equal(0, result.Priorities["T-0081"]);
        Assert.All(result.Priorities.Values, value => Assert.InRange(value, 0, 79));
    }

    [Theory]
    [InlineData(150, new[] { 150, 90 }, new[] { 99, 90 })]
    [InlineData(90, new[] { 150, -10 }, new[] { 100, 0 })]
    [InlineData(-10, new[] { 50 }, new[] { 50 })]
    public void ExtremeTargetsAndLegacyValuesAreClampedIntoBounds(
        int target,
        int[] existingPriorities,
        int[] expectedPriorities)
    {
        // Arrange
        PriorityScaleEntry[] existing = Entries(existingPriorities);

        // Act
        PriorityScaleResult result = PriorityScale.Rescale(target, existing);

        // Assert
        Assert.Equal(PriorityScale.Clamp(target), result.TargetPriority);
        Assert.Equal(expectedPriorities, existing.Select(entry => result.Priorities[entry.Id]));
        Assert.All(result.Priorities.Values, value => Assert.InRange(value, 0, 100));
    }

    [Fact]
    public void HighTargetRescaleIsIdempotentOnItsOwnOutput()
    {
        // Arrange
        PriorityScaleEntry[] existing = new[]
        {
            Entry("A", 96),
            Entry("B", 96),
            Entry("C", 81),
            Entry("D", 40),
        };
        PriorityScaleResult first = PriorityScale.Rescale(91, existing);
        PriorityScaleEntry[] onceRescaled = existing
            .Select(entry => Entry(entry.Id, first.Priorities[entry.Id], entry.CreatedAt))
            .ToArray();

        // Act
        PriorityScaleResult second = PriorityScale.Rescale(91, onceRescaled);

        // Assert
        Assert.Equal(
            existing.Select(entry => first.Priorities[entry.Id]),
            existing.Select(entry => second.Priorities[entry.Id]));
    }

    [Fact]
    public void LowTargetRescaleIsIdempotentOnAlreadyClampedValues()
    {
        // Arrange
        PriorityScaleEntry[] existing = Entries([120, 70, -5]);
        PriorityScaleResult first = PriorityScale.Rescale(60, existing);
        PriorityScaleEntry[] onceRescaled = existing
            .Select(entry => Entry(entry.Id, first.Priorities[entry.Id]))
            .ToArray();

        // Act
        PriorityScaleResult second = PriorityScale.Rescale(60, onceRescaled);

        // Assert
        Assert.Equal(
            existing.Select(entry => first.Priorities[entry.Id]),
            existing.Select(entry => second.Priorities[entry.Id]));
    }

    private static PriorityScaleEntry Entry(
        string id,
        int priority,
        string createdAt = SameTime) =>
        new(id, priority, createdAt);

    private static PriorityScaleEntry[] Entries(IReadOnlyList<int> priorities) =>
        priorities
            .Select((priority, index) => Entry($"T-{index + 1:0000}", priority))
            .ToArray();
}
