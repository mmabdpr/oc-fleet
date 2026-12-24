using OcFleet.Core;

namespace OcFleet.Tests;

// Test kind: state-based unit tests of the pure glossary brief renderer.
public sealed class GlossaryBriefTests
{
    private static GlossaryTerm Term(string name, string definition, params string[] aliases) =>
        new()
        {
            Term = name,
            Definition = definition,
            Aliases = aliases,
            CreatedAt = "2026-01-01T00:00:00Z",
            UpdatedAt = "2026-01-01T00:00:00Z",
        };

    [Fact]
    public void RenderWithoutTermsReturnsNoneDefinedLine()
    {
        // Arrange
        IEnumerable<GlossaryTerm> terms = [];

        // Act
        var text = GlossaryBrief.Render(terms);

        // Assert
        Assert.Equal("GLOSSARY: none defined", text);
    }

    [Fact]
    public void RenderSingleTermWithoutAliasesOmitsAvoidSuffix()
    {
        // Arrange
        IEnumerable<GlossaryTerm> terms = [Term("Order", "A purchase")];

        // Act
        var text = GlossaryBrief.Render(terms);

        // Assert
        Assert.Equal("GLOSSARY:\n- Order: A purchase", text);
    }

    [Fact]
    public void RenderListsAliasesToAvoidSeparatedByCommas()
    {
        // Arrange
        IEnumerable<GlossaryTerm> terms = [Term("Order", "A purchase", "basket", "cart")];

        // Act
        var text = GlossaryBrief.Render(terms);

        // Assert
        Assert.Equal("GLOSSARY:\n- Order: A purchase (avoid: basket, cart)", text);
    }

    [Fact]
    public void RenderOrdersTermsByOrdinalName()
    {
        // Arrange
        IEnumerable<GlossaryTerm> terms = [Term("beta", "b"), Term("Zeta", "z"), Term("Alpha", "a", "x")];

        // Act
        var text = GlossaryBrief.Render(terms);

        // Assert
        Assert.Equal("GLOSSARY:\n- Alpha: a (avoid: x)\n- Zeta: z\n- beta: b", text);
    }
}
