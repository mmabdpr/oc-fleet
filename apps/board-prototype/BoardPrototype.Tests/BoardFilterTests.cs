using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the pure read-only card filter.
/// </summary>
public sealed class BoardFilterTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void CardsWithoutQueryReturnsACopyInOriginalOrder()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("sample-task-01", title: "First", owner: null, touches: []),
            Card("sample-task-02", title: "Second", owner: "worker", touches: []),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> filtered = BoardFilter.Cards(cards, null);

        // Assert
        Assert.NotSame(cards, filtered);
        Assert.Equal(["sample-task-01", "sample-task-02"], filtered.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CardsWithWhitespaceQueryReturnsACopy()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[] { Card("sample-task-01", title: "First", owner: null, touches: []) };

        // Act
        IReadOnlyList<BoardCardSnapshot> filtered = BoardFilter.Cards(cards, "   ");

        // Assert
        Assert.Equal(["sample-task-01"], filtered.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData(" TASK-01 ", "sample-task-01")]
    [InlineData("memory", "sample-task-02")]
    [InlineData("WORKER-A", "sample-task-01")]
    [InlineData("docs/GUIDE", "sample-task-02")]
    public void CardsMatchesIdTitleOwnerAndTouchesCaseInsensitively(
        string query,
        string expectedId)
    {
        // Arrange
        BoardCardSnapshot[] cards = new[]
        {
            Card("sample-task-01", title: "Stream snapshots", owner: "worker-a", touches: ["apps/board"]),
            Card("sample-task-02", title: "Measure memory", owner: "worker-b", touches: ["docs/guide"]),
        };

        // Act
        IReadOnlyList<BoardCardSnapshot> filtered = BoardFilter.Cards(cards, query);

        // Assert
        Assert.Equal([expectedId], filtered.Select(card => card.Id));
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void MatchesDoesNotSpanSeparateFieldsOrTouches()
    {
        // Arrange
        BoardCardSnapshot card = Card(
            "sample-task-01",
            title: "Stream snapshots",
            owner: "worker-a",
            touches: ["docs/guide", "apps/board"]);

        // Act
        var matches = BoardFilter.Matches(card, "guide apps");

        // Assert
        Assert.False(matches);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CardsReturnsEmptyWhenNothingMatches()
    {
        // Arrange
        BoardCardSnapshot[] cards = new[] { Card("sample-task-01", title: "First", owner: null, touches: []) };

        // Act
        IReadOnlyList<BoardCardSnapshot> filtered = BoardFilter.Cards(cards, "missing");

        // Assert
        Assert.Empty(filtered);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void CardsRejectsNullCards()
    {
        // Arrange
        IReadOnlyList<BoardCardSnapshot> cards = null!;

        // Act
        Exception exception = Record.Exception(() => BoardFilter.Cards(cards, "x"));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    // Test kind: state-based unit/microtest.
    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void MatchesTreatsBlankQueryAsMatch(string? query)
    {
        // Arrange
        BoardCardSnapshot card = Card("sample-task-01", title: "First", owner: "worker", touches: []);

        // Act
        var matched = BoardFilter.Matches(card, query);

        // Assert
        Assert.True(matched);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void MatchesRejectsNullCard()
    {
        // Arrange
        BoardCardSnapshot card = null!;

        // Act
        Exception exception = Record.Exception(() => BoardFilter.Matches(card, "x"));

        // Assert
        Assert.IsType<ArgumentNullException>(exception);
    }

    private static BoardCardSnapshot Card(
        string id,
        string title,
        string? owner,
        IReadOnlyList<string> touches) =>
        new(
            id,
            title,
            "S",
            "standard",
            10,
            0,
            1,
            [],
            null,
            false,
            false,
            owner,
            touches,
            "2026-01-01T08:00:00Z",
            "2026-01-01T12:00:00Z",
            null,
            null);
}
