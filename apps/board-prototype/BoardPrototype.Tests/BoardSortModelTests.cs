using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the pure sorting and synced-sorting model.
/// </summary>
public sealed class BoardSortModelTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void DefaultStartsWithSynchronizedUpdatedDescendingForEveryColumn()
    {
        // Arrange
        var expected = new BoardSort("updated", "desc");

        // Act
        BoardSortState state = BoardSortModel.Default();

        // Assert
        Assert.True(state.Sync);
        Assert.Equal(expected, state.Active);
        Assert.Equal(8, state.Columns.Count);
        Assert.All(state.Columns.Values, sort => Assert.Equal(expected, sort));
        Assert.Equal(9, BoardSortModel.All.Count);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("backlog", new[] { "default", "priority", "created", "updated", "title", "size", "topological" })]
    [InlineData("ready", new[] { "default", "priority", "created", "updated", "title", "size", "topological" })]
    [InlineData("doing", new[] { "default", "priority", "created", "updated", "started", "title", "size", "topological" })]
    [InlineData("review", new[] { "default", "priority", "created", "updated", "started", "title", "size", "topological" })]
    [InlineData("blocked", new[] { "default", "priority", "created", "updated", "started", "title", "size", "topological" })]
    [InlineData("cancelled", new[] { "default", "priority", "created", "updated", "started", "title", "size", "topological" })]
    [InlineData("done", new[] { "default", "priority", "created", "updated", "completed", "started", "title", "size", "topological" })]
    [InlineData("archived", new[] { "default", "priority", "created", "updated", "completed", "started", "title", "size", "topological" })]
    [InlineData("unknown-column", new[] { "default", "priority", "created", "updated", "completed", "started", "title", "size", "topological" })]
    public void ChoicesForFiltersOptionsByColumn(string column, string[] expectedKeys)
    {
        // Arrange
        var expected = expectedKeys;

        // Act
        IReadOnlyList<BoardSortChoice> options = BoardSortModel.ChoicesFor(column);

        // Assert
        Assert.Equal(expected, options.Select(option => option.Key));
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("priority", "desc")]
    [InlineData("title", "asc")]
    [InlineData("size", "asc")]
    [InlineData("created", "desc")]
    [InlineData("updated", "desc")]
    [InlineData("completed", "desc")]
    [InlineData("started", "desc")]
    [InlineData("topological", "asc")]
    public void DefaultDirectionMatchesTheSharedSortTable(string key, string expected)
    {
        // Arrange
        var expectedDirection = expected;

        // Act
        var direction = BoardSortModel.DefaultDirection(key);

        // Assert
        Assert.Equal(expectedDirection, direction);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void DefaultDirectionRejectsUnknownKey()
    {
        // Arrange
        const string key = "unknown";

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.DefaultDirection(key));

        // Assert
        Assert.IsType<ArgumentException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void LabelReturnsTheLongChoiceLabel()
    {
        // Arrange
        const string key = "updated";

        // Act
        var label = BoardSortModel.Label(key);

        // Assert
        Assert.Equal("Last changed", label);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ShortLabelReturnsTheSharedShortLabel()
    {
        // Arrange
        const string key = "updated";

        // Act
        var label = BoardSortModel.ShortLabel(key);

        // Assert
        Assert.Equal("Changed", label);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("backlog", "Sort Backlog")]
    [InlineData("ready", "Sort Ready")]
    [InlineData("doing", "Sort In progress")]
    [InlineData("review", "Sort Review")]
    [InlineData("blocked", "Sort Blocked")]
    [InlineData("done", "Sort Done")]
    [InlineData("cancelled", "Sort Cancelled")]
    [InlineData("archived", "Sort Archived")]
    [InlineData("all", "Sort All")]
    [InlineData("customlane", "Sort Customlane")]
    [InlineData("Custom Lane", "Sort Custom Lane")]
    [InlineData("", "Sort ")]
    public void DialogTitleUsesTheSharedColumnTitlesAndFallback(string column, string expected)
    {
        // Arrange
        var expectedTitle = expected;

        // Act
        var title = BoardSortModel.DialogTitle(column);

        // Assert
        Assert.Equal(expectedTitle, title);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("asc", "Asc ↑")]
    [InlineData("desc", "Desc ↓")]
    public void DirectionHintUsesTheSharedLabels(string direction, string expected)
    {
        // Arrange
        var expectedHint = expected;

        // Act
        var hint = BoardSortModel.DirectionHint(direction);

        // Assert
        Assert.Equal(expectedHint, hint);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData(true, "Link sorts: on")]
    [InlineData(false, "Link sorts: off")]
    public void LinkSortsLabelUsesTheSharedLabels(bool sync, string expected)
    {
        // Arrange
        var expectedLabel = expected;

        // Act
        var label = BoardSortModel.LinkSortsLabel(sync);

        // Assert
        Assert.Equal(expectedLabel, label);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplyRejectsNullState()
    {
        // Arrange
        BoardSortState state = null!;

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.Apply(state, "doing", "priority"));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplyRejectsUnknownChoice()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.Apply(state, "doing", "unknown"));

        // Assert
        Assert.IsType<ArgumentException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplyExplicitDirectionRejectsUnknownDirection()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        Exception exception = Record.Exception(
            () => BoardSortModel.Apply(state, "doing", "priority", "sideways"));

        // Assert
        Assert.IsType<ArgumentException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplyDefaultClearsActiveAndColumnsWhenSynchronized()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        BoardSortState updated = BoardSortModel.Apply(state, "doing", "default");

        // Assert
        Assert.True(updated.Sync);
        Assert.Null(updated.Active);
        Assert.Empty(updated.Columns);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplyDefaultRemovesOnlyTheSelectedColumnWhenUnsynchronized()
    {
        // Arrange
        var state = new BoardSortState(
            false,
            null,
            new Dictionary<string, BoardSort>(StringComparer.Ordinal)
            {
                ["doing"] = new("title", "asc"),
                ["ready"] = new("priority", "asc"),
            });

        // Act
        BoardSortState updated = BoardSortModel.Apply(state, "doing", "default");

        // Assert
        Assert.False(updated.Sync);
        Assert.Null(updated.Active);
        Assert.False(updated.Columns.ContainsKey("doing"));
        Assert.Equal("priority", updated.Columns["ready"].Key);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplySelectedChoiceKeepsSynchronizedColumnsInStep()
    {
        // Arrange
        var state = new BoardSortState(
            true,
            new BoardSort("updated", "desc"),
            new Dictionary<string, BoardSort>(StringComparer.Ordinal)
            {
                ["custom"] = new("title", "asc"),
            });

        // Act
        BoardSortState updated = BoardSortModel.Apply(state, "doing", "priority", "desc");

        // Assert
        Assert.True(updated.Sync);
        Assert.Equal(new BoardSort("priority", "desc"), updated.Active);
        Assert.Equal(new BoardSort("priority", "desc"), updated.Columns["doing"]);
        Assert.Equal(new BoardSort("priority", "desc"), updated.Columns["custom"]);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplySelectedChoiceUsesDefaultDirectionAndUnsynchronizedColumnMap()
    {
        // Arrange
        var state = new BoardSortState(
            false,
            new BoardSort("updated", "desc"),
            new Dictionary<string, BoardSort>(StringComparer.Ordinal)
            {
                ["doing"] = new("updated", "desc"),
            });

        // Act
        BoardSortState updated = BoardSortModel.Apply(state, "ready", "title");

        // Assert
        Assert.False(updated.Sync);
        Assert.Equal(new BoardSort("title", "asc"), updated.Active);
        Assert.Equal(new BoardSort("title", "asc"), updated.Columns["ready"]);
        Assert.Equal(new BoardSort("updated", "desc"), updated.Columns["doing"]);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void FlipSynchronizedSortReversesDirectionForEveryColumn()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        BoardSortState updated = BoardSortModel.Flip(state, "doing");

        // Assert
        Assert.Equal(new BoardSort("updated", "asc"), updated.Active);
        Assert.All(updated.Columns.Values, sort => Assert.Equal("asc", sort.Direction));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void FlipAscendingSortReversesItToDescending()
    {
        // Arrange
        var state = new BoardSortState(
            true,
            new BoardSort("priority", "asc"),
            new Dictionary<string, BoardSort>(StringComparer.Ordinal));

        // Act
        BoardSortState updated = BoardSortModel.Flip(state, "doing");

        // Assert
        Assert.Equal(new BoardSort("priority", "desc"), updated.Active);
        Assert.All(updated.Columns.Values, sort => Assert.Equal("desc", sort.Direction));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void FlipUnsynchronizedSortUpdatesOnlyThatColumn()
    {
        // Arrange
        var state = new BoardSortState(
            false,
            new BoardSort("updated", "desc"),
            new Dictionary<string, BoardSort>(StringComparer.Ordinal)
            {
                ["doing"] = new("updated", "desc"),
                ["ready"] = new("updated", "desc"),
            });

        // Act
        BoardSortState updated = BoardSortModel.Flip(state, "doing");

        // Assert
        Assert.Equal(new BoardSort("updated", "asc"), updated.Active);
        Assert.Equal("asc", updated.Columns["doing"].Direction);
        Assert.Equal("desc", updated.Columns["ready"].Direction);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void FlipLeavesStateUnchangedWhenNoSortIsActive()
    {
        // Arrange
        var state = new BoardSortState(
            true,
            null,
            new Dictionary<string, BoardSort>(StringComparer.Ordinal));

        // Act
        BoardSortState updated = BoardSortModel.Flip(state, "doing");

        // Assert
        Assert.Same(state, updated);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void FlipLeavesUnsynchronizedColumnUnchangedWhenItHasNoSort()
    {
        // Arrange
        var state = new BoardSortState(
            false,
            null,
            new Dictionary<string, BoardSort>(StringComparer.Ordinal));

        // Act
        BoardSortState updated = BoardSortModel.Flip(state, "doing");

        // Assert
        Assert.Same(state, updated);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void FlipRejectsNullState()
    {
        // Arrange
        BoardSortState state = null!;

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.Flip(state, "doing"));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ToggleSyncTurnsSynchronizationOffWhileKeepingColumns()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        BoardSortState updated = BoardSortModel.ToggleSync(state);

        // Assert
        Assert.False(updated.Sync);
        Assert.Equal(state.Active, updated.Active);
        Assert.Equal(state.Columns, updated.Columns);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ToggleSyncTurnsSynchronizationOnWithActiveSortForEveryColumn()
    {
        // Arrange
        var active = new BoardSort("priority", "asc");
        var state = new BoardSortState(
            false,
            active,
            new Dictionary<string, BoardSort>(StringComparer.Ordinal)
            {
                ["doing"] = new("title", "asc"),
            });

        // Act
        BoardSortState updated = BoardSortModel.ToggleSync(state);

        // Assert
        Assert.True(updated.Sync);
        Assert.Equal(active, updated.Active);
        Assert.Equal(8, updated.Columns.Count);
        Assert.All(updated.Columns.Values, sort => Assert.Equal(active, sort));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ToggleSyncClearsColumnsWhenTurningOnWithoutAnActiveSort()
    {
        // Arrange
        var state = new BoardSortState(
            false,
            null,
            new Dictionary<string, BoardSort>(StringComparer.Ordinal)
            {
                ["doing"] = new("title", "asc"),
            });

        // Act
        BoardSortState updated = BoardSortModel.ToggleSync(state);

        // Assert
        Assert.True(updated.Sync);
        Assert.Empty(updated.Columns);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ToggleSyncRejectsNullState()
    {
        // Arrange
        BoardSortState state = null!;

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.ToggleSync(state));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void EffectiveReturnsActiveSortWhenSynchronized()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        BoardSort? sort = BoardSortModel.Effective(state, "doing");

        // Assert
        Assert.Equal(state.Active, sort);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void EffectiveReturnsPerColumnSortWhenUnsynchronized()
    {
        // Arrange
        var state = new BoardSortState(
            false,
            new BoardSort("priority", "asc"),
            new Dictionary<string, BoardSort>(StringComparer.Ordinal)
            {
                ["doing"] = new("title", "asc"),
            });

        // Act
        BoardSort? sort = BoardSortModel.Effective(state, "doing");

        // Assert
        Assert.Equal(new BoardSort("title", "asc"), sort);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void EffectiveReturnsNullWhenUnsynchronizedColumnHasNoSort()
    {
        // Arrange
        var state = new BoardSortState(
            false,
            new BoardSort("priority", "asc"),
            new Dictionary<string, BoardSort>(StringComparer.Ordinal));

        // Act
        BoardSort? sort = BoardSortModel.Effective(state, "doing");

        // Assert
        Assert.Null(sort);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void EffectiveRejectsNullState()
    {
        // Arrange
        BoardSortState state = null!;

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.Effective(state, "doing"));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsWithoutSortReturnsACopyInOriginalOrder()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("b", priority: 20),
            Card("a", priority: 10),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, null);

        // Assert
        Assert.NotSame(cards, sorted);
        Assert.Equal(["b", "a"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsRejectsNullCards()
    {
        // Arrange
        IReadOnlyList<BoardCardSnapshot> cards = null!;

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.SortCards(cards, null));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsOrdersPriorityAscendingAndBreaksTiesById()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("b", priority: 10),
            Card("a", priority: 10),
            Card("c", priority: 20),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("priority", "asc"));

        // Assert
        Assert.Equal(["a", "b", "c"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("asc", new[] { "a", "c", "b" })]
    [InlineData("desc", new[] { "b", "c", "a" })]
    public void SortCardsOrdersPriorityByDirection(string direction, string[] expectedIds)
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("a", priority: 10),
            Card("b", priority: 30),
            Card("c", priority: 20),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("priority", direction));

        // Assert
        Assert.Equal(expectedIds, sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("asc", new[] { "oldest", "newest", "missing-a", "missing-b" })]
    [InlineData("desc", new[] { "newest", "oldest", "missing-a", "missing-b" })]
    public void SortCardsKeepsMissingValuesLastInBothDirections(string direction, string[] expectedIds)
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("missing-a", completedAt: null),
            Card("newest", completedAt: "2026-01-01T12:00:00Z"),
            Card("missing-b", completedAt: " "),
            Card("oldest", completedAt: "2026-01-01T08:00:00Z"),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("completed", direction));

        // Assert
        Assert.Equal(expectedIds, sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsKeepsAMissingLeftValueLast()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("missing", createdAt: " "),
            Card("present", createdAt: "2026-01-01T08:00:00Z"),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("created", "asc"));

        // Assert
        Assert.Equal(["present", "missing"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsOrdersTitleCaseInsensitivelyAndTieBreaksById()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("c", title: "beta"),
            Card("b", title: "Alpha"),
            Card("a", title: "alpha"),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("title", "asc"));

        // Assert
        Assert.Equal(["a", "b", "c"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsOrdersSizeByRankAndKeepsUnknownSizeLast()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("unknown", size: "XL"),
            Card("large", size: "L"),
            Card("xs", size: "XS"),
            Card("medium", size: "M"),
            Card("small", size: "S"),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("size", "asc"));

        // Assert
        Assert.Equal(["xs", "small", "medium", "large", "unknown"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("created")]
    [InlineData("updated")]
    [InlineData("started")]
    public void SortCardsOrdersTimeFieldsAscending(string key)
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("b", createdAt: "2026-01-01T09:00:00Z", updatedAt: "2026-01-01T09:00:00Z", startedAt: "2026-01-01T09:00:00Z"),
            Card("a", createdAt: "2026-01-01T08:00:00Z", updatedAt: "2026-01-01T08:00:00Z", startedAt: "2026-01-01T08:00:00Z"),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort(key, "asc"));

        // Assert
        Assert.Equal(["a", "b"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsRejectsUnknownSortKey()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[] { Card("a"), Card("b") };
        var sort = new BoardSort("unknown", "asc");

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.SortCards(cards, sort));

        // Assert
        InvalidOperationException failure = Assert.IsType<InvalidOperationException>(exception);
        Assert.IsType<ArgumentException>(failure.InnerException);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplySharedSortsEveryColumnWhenTheChoiceIsOnlyOfferedOnDone()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        BoardSortState shared = BoardSortModel.ApplyShared(state, "completed", "asc");

        // Assert
        Assert.True(shared.Sync);
        Assert.Equal(new BoardSort("completed", "asc"), shared.Active);
        Assert.Equal(8, shared.Columns.Count);
        Assert.All(shared.Columns.Values, sort => Assert.Equal(new BoardSort("completed", "asc"), sort));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplySharedDefaultClearsTheSharedSort()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Apply(BoardSortModel.Default(), "doing", "priority");

        // Act
        BoardSortState shared = BoardSortModel.ApplyShared(state, "default");

        // Assert
        Assert.True(shared.Sync);
        Assert.Null(shared.Active);
        Assert.Empty(shared.Columns);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplySharedEnablesSyncForAChoiceFromAnUnsynchronizedState()
    {
        // Arrange
        BoardSortState state = BoardSortModel.ToggleSync(BoardSortModel.Default());

        // Act
        BoardSortState shared = BoardSortModel.ApplyShared(state, "title");

        // Assert
        Assert.True(shared.Sync);
        Assert.Equal(new BoardSort("title", "asc"), shared.Active);
        Assert.All(shared.Columns.Values, sort => Assert.Equal(new BoardSort("title", "asc"), sort));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplySharedRejectsNullState()
    {
        // Arrange
        BoardSortState state = null!;

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.ApplyShared(state, "title"));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData("unknown", null)]
    [InlineData("title", "sideways")]
    public void ApplySharedValidatesChoiceAndDirection(string choice, string? direction)
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.ApplyShared(state, choice, direction));

        // Assert
        Assert.IsType<ArgumentException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplyTopologicalSortUsesFixedAscendingDirection()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        BoardSortState updated = BoardSortModel.Apply(state, "doing", "topological");

        // Assert
        Assert.Equal(new BoardSort("topological", "asc"), updated.Active);
        Assert.All(updated.Columns.Values, sort => Assert.Equal(new BoardSort("topological", "asc"), sort));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplyTopologicalSortRejectsADescendingDirection()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.Apply(state, "doing", "topological", "desc"));

        // Assert
        ArgumentException failure = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("fixed", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void ApplySharedTopologicalSortRejectsTheCliDescendingDirection()
    {
        // Arrange
        BoardSortState state = BoardSortModel.Default();

        // Act
        Exception exception = Record.Exception(() => BoardSortModel.ApplyShared(state, "topological", "desc"));

        // Assert
        ArgumentException failure = Assert.IsType<ArgumentException>(exception);
        Assert.Contains("fixed", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void FlipTopologicalSortIsANoOp()
    {
        // Arrange
        var sort = new BoardSort("topological", "asc");
        var state = new BoardSortState(
            true,
            sort,
            new Dictionary<string, BoardSort>(StringComparer.Ordinal) { ["doing"] = sort });

        // Act
        BoardSortState updated = BoardSortModel.Flip(state, "doing");

        // Assert
        Assert.Same(state, updated);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalDirectDependencyPlacesPrerequisiteFirst()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("dependent", priority: 100, dependencies: ["prerequisite"]),
            Card("prerequisite", priority: 1),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(["prerequisite", "dependent"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalTransitiveChainOrdersEveryDependency()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("third", priority: 100, dependencies: ["second"]),
            Card("second", priority: 90, dependencies: ["first"]),
            Card("first", priority: 1),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(["first", "second", "third"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalDiamondUsesPriorityForReadyComponents()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("d", priority: 100, dependencies: ["b", "c"]),
            Card("b", priority: 10, dependencies: ["a"]),
            Card("c", priority: 20, dependencies: ["a"]),
            Card("a", priority: 1),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(["a", "c", "b", "d"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalLetsUnrelatedHigherPriorityTasksPrecedePrerequisites()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("dependent", priority: 50, dependencies: ["prerequisite"]),
            Card("prerequisite", priority: 1),
            Card("high", priority: 100),
            Card("medium", priority: 75),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(["high", "medium", "prerequisite", "dependent"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalBreaksTiesByOrdinalTaskId()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("c", priority: 99, dependencies: ["b"]),
            Card("b", priority: 5),
            Card("a", priority: 5),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(["a", "b", "c"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalIgnoresMissingDependencies()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("a", priority: 5, dependencies: ["missing"]),
            Card("b", priority: 10),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(["b", "a"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void TopologicalOrderRetainsSelfLoopAndFlagsCycle()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("self", priority: 5, dependencies: ["self"]),
            Card("other", priority: 10),
        };

        // Act
        TopologicalSortResult result = BoardSortModel.TopologicalOrder(cards);

        // Assert
        Assert.True(result.HasCycle);
        Assert.Equal(["other", "self"], result.Ids);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalRetainsSelfLoop()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("self", priority: 5, dependencies: ["self"]),
            Card("other", priority: 10),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(["other", "self"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void TopologicalOrderOrdersCycleMembersByPriorityAndId()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("a", priority: 1, dependencies: ["b"]),
            Card("b", priority: 10, dependencies: ["a"]),
            Card("x", priority: 5),
        };

        // Act
        TopologicalSortResult result = BoardSortModel.TopologicalOrder(cards);

        // Assert
        Assert.True(result.HasCycle);
        Assert.Equal(["b", "a", "x"], result.Ids);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalOrdersCycleMembersByPriorityAndId()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("a", priority: 1, dependencies: ["b"]),
            Card("b", priority: 10, dependencies: ["a"]),
            Card("x", priority: 5),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(["b", "a", "x"], sorted.Select(card => card.Id));
        Assert.Equal(cards.Length, sorted.Count);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void TopologicalOrderEmptyCardsReturnsEmptyWithoutCycle()
    {
        // Arrange
        BoardCardSnapshot[] cards = [];

        // Act
        TopologicalSortResult result = BoardSortModel.TopologicalOrder(cards);

        // Assert
        Assert.Empty(result.Ids);
        Assert.False(result.HasCycle);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void TopologicalOrderUpdatesMinimumComponentIdAcrossCycleMembers()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("b", priority: 10, dependencies: ["a"]),
            Card("a", priority: 1, dependencies: ["b"]),
        };

        // Act
        TopologicalSortResult result = BoardSortModel.TopologicalOrder(cards);

        // Assert
        Assert.True(result.HasCycle);
        Assert.Equal(["b", "a"], result.Ids);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsByTopologicalKeepsCardsMissingFromTheOrderLast()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[] { Card("a"), Card("b") };
        var order = new TopologicalSortResult(["b"], false);

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCardsByTopological(cards, order);

        // Assert
        Assert.Equal(["b", "a"], sorted.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void SortCardsTopologicalHandlesALongChainIteratively()
    {
        // Arrange
        const int count = 2500;
        BoardCardSnapshot[] cards = Enumerable.Range(0, count)
            .Reverse()
            .Select(index => Card(
                $"T-{index:D4}",
                priority: count - index,
                dependencies: index == 0 ? [] : [$"T-{index - 1:D4}"]))
            .ToArray();

        // Act
        IReadOnlyList<BoardCardSnapshot> sorted = BoardSortModel.SortCards(cards, new BoardSort("topological", "asc"));

        // Assert
        Assert.Equal(
            Enumerable.Range(0, count).Select(index => $"T-{index:D4}"),
            sorted.Select(card => card.Id));
    }

    private static BoardCardSnapshot Card(
        string id,
        int priority = 10,
        string size = "M",
        string title = "Task",
        string createdAt = "2026-01-01T08:00:00Z",
        string updatedAt = "2026-01-01T12:00:00Z",
        string? completedAt = null,
        string? startedAt = null,
        IReadOnlyList<string>? dependencies = null) =>
        new(
            id,
            title,
            size,
            "standard",
            priority,
            0,
            1,
            dependencies ?? [],
            null,
            false,
            false,
            null,
            [],
            createdAt,
            updatedAt,
            completedAt,
            startedAt);
}
