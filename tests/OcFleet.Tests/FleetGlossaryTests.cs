using OcFleet.Core;

namespace OcFleet.Tests;

// Test kind: state-based unit tests of the glossary store on a real temp directory.
public sealed class FleetGlossaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-glossary-{Guid.NewGuid():N}");

    public FleetGlossaryTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private FleetGlossary Store(IClock? clock = null) =>
        new(_root, clock ?? TestClocks.Fixed("2026-01-02T03:04:05Z"), TestFiles.FileSystem);

    [Fact]
    public void AddThenListReturnsNormalizedTerm()
    {
        // Arrange
        var store = Store();

        // Act
        store.Add("  Work   Order ", " a job ", ["  Ticket ", "ticket", ""], ["src/"]);
        var listed = store.List();

        // Assert
        var term = Assert.Single(listed);
        Assert.Equal("Work Order", term.Term);
        Assert.Equal("a job", term.Definition);
        Assert.Equal(["Ticket"], term.Aliases);
        Assert.Equal("active", term.Status);
    }

    [Fact]
    public void GetIsCaseAndSpaceInsensitive()
    {
        // Arrange
        var store = Store();
        store.Add("Work Order", "a job");

        // Act
        var found = store.Get(" work  ORDER ");

        // Assert
        Assert.Equal("Work Order", found.Term);
    }

    [Fact]
    public void GetUnknownTermThrows()
    {
        // Arrange
        var store = Store();

        // Act
        var error = Assert.Throws<FleetException>(() => store.Get("nope"));

        // Assert
        Assert.Equal("term_not_found", error.Code);
    }

    [Theory]
    [InlineData("", "d")]
    [InlineData("t", "  ")]
    public void AddRequiresTermAndDefinition(string term, string definition)
    {
        // Arrange
        var store = Store();

        // Act
        var error = Assert.Throws<FleetException>(() => store.Add(term, definition));

        // Assert
        Assert.Equal("validation", error.Code);
    }

    [Fact]
    public void AddDuplicateTermIsRejectedEvenWhenArchived()
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d");
        store.Archive("Order");

        // Act
        var error = Assert.Throws<FleetException>(() => store.Add("order", "again"));

        // Assert
        Assert.Equal("term_exists", error.Code);
    }

    [Theory]
    [InlineData("Basket", "Order")]
    [InlineData("Basket", "cart")]
    [InlineData("Cart", "Basket")]
    public void AddAliasCollidingWithActiveTermOrAliasIsRejected(string newTerm, string alias)
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d", ["cart"]);

        // Act
        var error = Assert.Throws<FleetException>(() => store.Add(newTerm, "d2", [alias]));

        // Assert
        Assert.Equal("alias_collision", error.Code);
    }

    [Fact]
    public void AddAliasEqualToOwnTermIsRejected()
    {
        // Arrange
        var store = Store();

        // Act
        var error = Assert.Throws<FleetException>(() => store.Add("Order", "d", ["order"]));

        // Assert
        Assert.Equal("alias_collision", error.Code);
    }

    [Fact]
    public void AddAliasMatchingArchivedTermIsAllowed()
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d", ["cart"]);
        store.Archive("Order");

        // Act
        var added = store.Add("Basket", "d2", ["cart"]);

        // Assert
        Assert.Equal(["cart"], added.Aliases);
    }

    [Fact]
    public void UpdateChangesFieldsAndKeepsOthers()
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d", ["cart"], ["src"]);

        // Act
        var updated = store.Update("order", new GlossaryUpdate { Definition = " new ", Aliases = ["basket"], Scope = ["docs"] });

        // Assert
        Assert.Equal("new", updated.Definition);
        Assert.Equal(["basket"], updated.Aliases);
        Assert.Equal(["docs"], updated.Scope);
        Assert.Equal("active", updated.Status);
    }

    [Fact]
    public void UpdateWithEmptyPatchChangesNothingButTimestamp()
    {
        // Arrange
        var store = Store();
        var original = store.Add("Order", "d", ["cart"], ["src"]);

        // Act
        var updated = store.Update("Order", new GlossaryUpdate());

        // Assert
        Assert.Equal(original.Definition, updated.Definition);
        Assert.Equal(original.Aliases, updated.Aliases);
        Assert.Equal(original.Scope, updated.Scope);
    }

    [Fact]
    public void UpdateLeavesOtherTermsUntouched()
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d");
        store.Add("Basket", "b");

        // Act
        store.Update("Order", new GlossaryUpdate { Definition = "new" });

        // Assert
        Assert.Equal("b", store.Get("Basket").Definition);
    }

    [Fact]
    public void PortDelegatesEveryOperationToTheStore()
    {
        // Arrange
        var port = new OcFleet.Engine.FleetGlossaryPort(_root, TestClocks.Fixed("2026-01-02T03:04:05Z"), TestFiles.FileSystem);

        // Act
        port.Add("Order", "d", ["cart"], ["src"]);
        port.Update("Order", new GlossaryUpdate { Definition = "new" });
        var shown = port.Get("Order");
        var listed = port.List(includeArchived: false, touches: null);
        port.Archive("Order");

        // Assert
        Assert.Equal("new", shown.Definition);
        Assert.Single(listed);
        Assert.Empty(port.List(includeArchived: false, touches: null));
    }

    [Fact]
    public void UpdateBlankDefinitionThrows()
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d");

        // Act
        var error = Assert.Throws<FleetException>(() => store.Update("Order", new GlossaryUpdate { Definition = " " }));

        // Assert
        Assert.Equal("validation", error.Code);
    }

    [Fact]
    public void UpdateUnknownTermThrows()
    {
        // Arrange
        var store = Store();

        // Act
        var error = Assert.Throws<FleetException>(() => store.Update("nope", new GlossaryUpdate()));

        // Assert
        Assert.Equal("term_not_found", error.Code);
    }

    [Fact]
    public void UpdateAliasCollisionThrows()
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d");
        store.Add("Basket", "d");

        // Act
        var error = Assert.Throws<FleetException>(() => store.Update("Basket", new GlossaryUpdate { Aliases = ["Order"] }));

        // Assert
        Assert.Equal("alias_collision", error.Code);
    }

    [Fact]
    public void ArchiveHidesTermFromDefaultListButKeepsIt()
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d");

        // Act
        var archived = store.Archive("Order");

        // Assert
        Assert.Equal("archived", archived.Status);
        Assert.Empty(store.List());
        Assert.Single(store.List(includeArchived: true));
    }

    [Fact]
    public void UpdateActiveTrueRestoresArchivedTerm()
    {
        // Arrange
        var store = Store();
        store.Add("Order", "d");
        store.Archive("Order");

        // Act
        var restored = store.Update("Order", new GlossaryUpdate { Active = true });

        // Assert
        Assert.Equal("active", restored.Status);
    }

    [Fact]
    public void ListWithTouchesReturnsGlobalAndOverlappingTermsOnly()
    {
        // Arrange
        var store = Store();
        store.Add("Zeta", "global");
        store.Add("Alpha", "scoped", scope: ["src/a"]);
        store.Add("Beta", "other", scope: ["docs"]);

        // Act
        var listed = store.List(touches: ["src/a/file.cs"]);

        // Assert
        Assert.Equal(["Alpha", "Zeta"], listed.Select(item => item.Term));
    }

    [Fact]
    public void ListWithEmptyTouchesReturnsEveryActiveTerm()
    {
        // Arrange
        var store = Store();
        store.Add("Alpha", "scoped", scope: ["src/a"]);

        // Act
        var listed = store.List(touches: []);

        // Assert
        Assert.Single(listed);
    }

    [Fact]
    public void SeedCreatesEmptyGlossaryOnlyWhenMissing()
    {
        // Arrange
        var store = Store();

        // Act
        var first = store.Seed();
        store.Add("Order", "d");
        var second = store.Seed();

        // Assert
        Assert.True(first);
        Assert.False(second);
        Assert.Single(store.List());
    }

    [Fact]
    public void ReadsNeverCreateTheFile()
    {
        // Arrange
        var store = Store();

        // Act
        _ = store.List();
        _ = store.Load();

        // Assert
        Assert.False(File.Exists(FleetRoot.GlossaryPath(_root)));
    }

    [Fact]
    public void LoadInvalidJsonThrowsInvalidGlossary()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, ".fleet"));
        File.WriteAllText(FleetRoot.GlossaryPath(_root), "{ nope");

        // Act
        var error = Assert.Throws<FleetException>(() => Store().Load());

        // Assert
        Assert.Equal("invalid_glossary", error.Code);
    }

    [Fact]
    public void LoadNullDocumentYieldsEmptyBook()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, ".fleet"));
        File.WriteAllText(FleetRoot.GlossaryPath(_root), "null");

        // Act
        var book = Store().Load();

        // Assert
        Assert.Empty(book.Terms);
    }

    [Fact]
    public void ConcurrentAddsAreAllRecorded()
    {
        // Arrange
        var names = Enumerable.Range(0, 8).Select(i => $"Term{i}").ToList();

        // Act
        Parallel.ForEach(names, new ParallelOptions { MaxDegreeOfParallelism = 4 }, name => Store(TestClocks.Real()).Add(name, "d"));

        // Assert
        Assert.Equal(names.Count, Store().List().Count);
    }

    [Fact]
    public void AddWhenLockIsHeldRetriesUntilReleased()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, ".fleet"));
        var held = TestFiles.FileSystem.OpenExclusive(Path.Combine(_root, ".fleet", FleetRoot.GlossaryLockName));
        var clock = new ReleasingClock(held);

        // Act
        Store(clock).Add("Order", "d");

        // Assert
        Assert.Equal(1, clock.Sleeps);
        Assert.Single(Store().List());
    }

    [Fact]
    public void AddWhenLockNeverReleasedGivesUpWithIoError()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, ".fleet"));
        using var held = TestFiles.FileSystem.OpenExclusive(Path.Combine(_root, ".fleet", FleetRoot.GlossaryLockName));
        var clock = TestClocks.Fixed("2026-01-02T03:04:05Z");

        // Act
        var error = Record.Exception(() => Store(clock).Add("Order", "d"));

        // Assert
        Assert.IsAssignableFrom<IOException>(error);
        Assert.Equal(59, clock.Sleeps.Count);
    }

    [Fact]
    public void GlossaryTermAppliesToGlobalScopeMatchesAnyTouches()
    {
        // Arrange
        var term = new GlossaryTerm { Term = "t", Definition = "d", CreatedAt = "x", UpdatedAt = "x" };

        // Act
        var applies = term.AppliesTo(["anything"]);

        // Assert
        Assert.True(applies);
    }

    private sealed class ReleasingClock(Stream held) : IClock
    {
        public int Sleeps { get; private set; }

        public DateTimeOffset UtcNow => new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        public void Sleep(TimeSpan duration)
        {
            Sleeps++;
            held.Dispose();
        }
    }
}
