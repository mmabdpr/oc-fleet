using System.Text.Json;
using OcFleet.Core;

namespace OcFleet.Tests;

// Test kind: collaboration tests of the engine routes against a fake glossary port.
public sealed partial class EngineTests
{
    [Fact]
    public void DispatchGlossaryListsWithDefaultsAndForwardsFilters()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        JsonElement result = Json(harness.Dispatch("glossary", Parse("{\"touches\":[\"src\"],\"include_archived\":true}")));

        // Assert
        Assert.Equal(1, result.GetProperty("count").GetInt32());
        Assert.True(harness.Glossary.LastIncludeArchived);
        Assert.Equal(["src"], harness.Glossary.LastTouches);
    }

    [Fact]
    public void DispatchGlossaryExcludesArchivedByDefault()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("glossary");

        // Assert
        Assert.False(harness.Glossary.LastIncludeArchived);
        Assert.Null(harness.Glossary.LastTouches);
    }

    [Fact]
    public void DispatchGlossaryBriefForwardsTouchesAndReturnsRenderedBlock()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        var result = harness.Dispatch("glossary_brief", Parse("{\"touches\":[\"src\"]}"));

        // Assert
        Assert.Equal("GLOSSARY: fake", result);
        Assert.Equal(["src"], harness.Glossary.LastTouches);
    }

    [Fact]
    public void DispatchGlossaryShowForwardsTerm()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("glossary_show", Parse("{\"term\":\"Order\"}"));

        // Assert
        Assert.Equal("Order", harness.Glossary.LastTerm);
    }

    [Fact]
    public void DispatchTermAddForwardsAliasesAndScope()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "term_add",
            Parse("{\"term\":\"Order\",\"definition\":\"d\",\"aliases\":[\"purchase\"],\"scope\":[\"src\"]}"));

        // Assert
        Assert.Equal("Order", harness.Glossary.LastTerm);
        Assert.Equal(["purchase"], harness.Glossary.LastAliases);
        Assert.Equal(["src"], harness.Glossary.LastScope);
    }

    [Fact]
    public void DispatchTermAddDefaultsAliasesAndScopeToEmpty()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("term_add", Parse("{\"term\":\"Order\",\"definition\":\"d\"}"));

        // Assert
        Assert.Empty(harness.Glossary.LastAliases!);
        Assert.Empty(harness.Glossary.LastScope!);
    }

    [Fact]
    public void DispatchTermUpdateOnlyForwardsProvidedFields()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("term_update", Parse("{\"term\":\"Order\",\"definition\":\"new\"}"));

        // Assert
        Assert.Equal("new", harness.Glossary.LastUpdate!.Definition);
        Assert.Null(harness.Glossary.LastUpdate.Aliases);
        Assert.Null(harness.Glossary.LastUpdate.Scope);
        Assert.Null(harness.Glossary.LastUpdate.Active);
    }

    [Fact]
    public void DispatchTermUpdateForwardsAliasesScopeAndActive()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch(
            "term_update",
            Parse("{\"term\":\"Order\",\"aliases\":[\"a\"],\"scope\":[\"src\"],\"active\":true}"));

        // Assert
        Assert.Equal(["a"], harness.Glossary.LastUpdate!.Aliases);
        Assert.Equal(["src"], harness.Glossary.LastUpdate.Scope);
        Assert.True(harness.Glossary.LastUpdate.Active);
    }

    [Fact]
    public void DispatchTermUpdateWithNullListsClearsThem()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("term_update", Parse("{\"term\":\"Order\",\"aliases\":null,\"scope\":null}"));

        // Assert
        Assert.Empty(harness.Glossary.LastUpdate!.Aliases!);
        Assert.Empty(harness.Glossary.LastUpdate.Scope!);
    }

    [Fact]
    public void DispatchTermArchiveForwardsTerm()
    {
        // Arrange
        var harness = new EngineHarness();

        // Act
        _ = harness.Dispatch("term_archive", Parse("{\"term\":\"Order\"}"));

        // Assert
        Assert.Equal("Order", harness.Glossary.LastTerm);
    }
}
