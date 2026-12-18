using BoardPrototype.Core;

namespace BoardPrototype.Tests;

/// <summary>
/// State-based unit tests for the pure view mapping. They assert the
/// framework-neutral descriptors that every UI host renders.
/// </summary>
public sealed class BoardViewBuilderTests
{
    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildMapsHeadingSummaryFooterColumnsAndCardText()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "Doing 1/2 · Ready 0",
            [
                new BoardColumnSnapshot(
                    "doing",
                    "DOING",
                    [
                        new BoardCardSnapshot(
                            "T-0001",
                            "Ship the prototype",
                            "M",
                            "risky",
                            Priority: 12,
                            Approvals: 1,
                            ReviewCount: 2,
                            Dependencies: ["T-0009", "T-0010"],
                            BlockedReason: "waiting on review",
                            LeaseExpired: true,
                            Unmerged: true),
                    ]),
                new BoardColumnSnapshot("ready", "READY", []),
            ]);

        // Act
        var view = BoardViewBuilder.Build(snapshot);

        // Assert
        Assert.Equal("Fleet board — demo", view.Heading);
        Assert.Equal("demo", view.BoardName);
        Assert.Equal("Doing 1/2 · Ready 0", view.StatusLine);
        Assert.Equal("Read-only board snapshot · 1 card in 2 columns", view.Footer);
        Assert.Equal(2, view.Columns.Count);

        var doing = view.Columns[0];
        Assert.Equal("doing", doing.AccentKey);
        Assert.Equal("DOING", doing.Heading);
        Assert.Equal(1, doing.Count);
        var card = Assert.Single(doing.Cards);
        Assert.Equal("T-0001", card.Id);
        Assert.Equal("Ship the prototype", card.Title);
        Assert.Equal("M · risky · P12 · reviews 1/2", card.Meta);
        Assert.Equal(["deps: T-0009, T-0010", "blocked: waiting on review"], card.Details);
        Assert.Equal(["lease expired", "unmerged"], card.Warnings);

        var ready = view.Columns[1];
        Assert.Equal("ready", ready.AccentKey);
        Assert.Equal("READY", ready.Heading);
        Assert.Equal(0, ready.Count);
        Assert.Empty(ready.Cards);
    }

    // Test kind: state-based unit/microtest.
    [Fact]
    public void BuildOmitsEmptyDetailsAndWarningsAndPluralizesCards()
    {
        // Arrange
        var snapshot = new BoardSnapshot(
            "/work/demo",
            "demo",
            "empty",
            [
                new BoardColumnSnapshot(
                    "backlog",
                    "BACKLOG",
                    [
                        new BoardCardSnapshot("T-0001", "First", "S", "standard", 50, 0, 1, [], null, false, false),
                        new BoardCardSnapshot("T-0002", "Second", "XS", "trivial", 60, 0, 1, [], null, false, false),
                    ]),
            ]);

        // Act
        var view = BoardViewBuilder.Build(snapshot);

        // Assert
        Assert.Equal("Read-only board snapshot · 2 cards in 1 columns", view.Footer);
        Assert.All(view.Columns[0].Cards, card =>
        {
            Assert.Empty(card.Details);
            Assert.Empty(card.Warnings);
        });
    }
}
