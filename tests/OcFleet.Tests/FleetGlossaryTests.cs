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
        FleetGlossary store = Store();

        // Act
        store.Add("  Work   Order ", " a job ", ["  Ticket ", "ticket", ""], ["src/"]);
        IReadOnlyList<GlossaryTerm> listed = store.List();

        // Assert
        GlossaryTerm term = Assert.Single(listed);
        Assert.Equal("Work Order", term.Term);
        Assert.Equal("a job", term.Definition);
        Assert.Equal(["Ticket"], term.Aliases);
        Assert.Equal("active", term.Status);
    }

    [Fact]
    public void GetIsCaseAndSpaceInsensitive()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Work Order", "a job");

        // Act
        GlossaryTerm found = store.Get(" work  ORDER ");

        // Assert
        Assert.Equal("Work Order", found.Term);
    }

    [Fact]
    public void GetUnknownTermThrows()
    {
        // Arrange
        FleetGlossary store = Store();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Get("nope"));

        // Assert
        Assert.Equal("term_not_found", error.Code);
    }

    [Theory]
    [InlineData("", "d")]
    [InlineData("t", "  ")]
    public void AddRequiresTermAndDefinition(string term, string definition)
    {
        // Arrange
        FleetGlossary store = Store();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Add(term, definition));

        // Assert
        Assert.Equal("validation", error.Code);
    }

    [Fact]
    public void AddDuplicateTermIsRejectedEvenWhenArchived()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Order", "d");
        store.Archive("Order");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Add("order", "again"));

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
        FleetGlossary store = Store();
        store.Add("Order", "d", ["cart"]);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Add(newTerm, "d2", [alias]));

        // Assert
        Assert.Equal("alias_collision", error.Code);
    }

    [Fact]
    public void AddAliasEqualToOwnTermIsRejected()
    {
        // Arrange
        FleetGlossary store = Store();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Add("Order", "d", ["order"]));

        // Assert
        Assert.Equal("alias_collision", error.Code);
    }

    [Fact]
    public void AddAliasMatchingArchivedTermIsAllowed()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Order", "d", ["cart"]);
        store.Archive("Order");

        // Act
        GlossaryTerm added = store.Add("Basket", "d2", ["cart"]);

        // Assert
        Assert.Equal(["cart"], added.Aliases);
    }

    [Fact]
    public void UpdateChangesFieldsAndKeepsOthers()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Order", "d", ["cart"], ["src"]);

        // Act
        GlossaryTerm updated = store.Update("order", new GlossaryUpdate { Definition = " new ", Aliases = ["basket"], Scope = ["docs"] });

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
        FleetGlossary store = Store();
        GlossaryTerm original = store.Add("Order", "d", ["cart"], ["src"]);

        // Act
        GlossaryTerm updated = store.Update("Order", new GlossaryUpdate());

        // Assert
        Assert.Equal(original.Definition, updated.Definition);
        Assert.Equal(original.Aliases, updated.Aliases);
        Assert.Equal(original.Scope, updated.Scope);
    }

    [Fact]
    public void UpdateLeavesOtherTermsUntouched()
    {
        // Arrange
        FleetGlossary store = Store();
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
        GlossaryTerm shown = port.Get("Order");
        IReadOnlyList<GlossaryTerm> listed = port.List(includeArchived: false, touches: null);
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
        FleetGlossary store = Store();
        store.Add("Order", "d");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Update("Order", new GlossaryUpdate { Definition = " " }));

        // Assert
        Assert.Equal("validation", error.Code);
    }

    [Fact]
    public void UpdateUnknownTermThrows()
    {
        // Arrange
        FleetGlossary store = Store();

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Update("nope", new GlossaryUpdate()));

        // Assert
        Assert.Equal("term_not_found", error.Code);
    }

    [Fact]
    public void UpdateAliasCollisionThrows()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Order", "d");
        store.Add("Basket", "d");

        // Act
        FleetException error = Assert.Throws<FleetException>(() => store.Update("Basket", new GlossaryUpdate { Aliases = ["Order"] }));

        // Assert
        Assert.Equal("alias_collision", error.Code);
    }

    [Fact]
    public void ArchiveHidesTermFromDefaultListButKeepsIt()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Order", "d");

        // Act
        GlossaryTerm archived = store.Archive("Order");

        // Assert
        Assert.Equal("archived", archived.Status);
        Assert.Empty(store.List());
        Assert.Single(store.List(includeArchived: true));
    }

    [Fact]
    public void UpdateActiveTrueRestoresArchivedTerm()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Order", "d");
        store.Archive("Order");

        // Act
        GlossaryTerm restored = store.Update("Order", new GlossaryUpdate { Active = true });

        // Assert
        Assert.Equal("active", restored.Status);
    }

    [Fact]
    public void ListWithTouchesReturnsGlobalAndOverlappingTermsOnly()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Zeta", "global");
        store.Add("Alpha", "scoped", scope: ["src/a"]);
        store.Add("Beta", "other", scope: ["docs"]);

        // Act
        IReadOnlyList<GlossaryTerm> listed = store.List(touches: ["src/a/file.cs"]);

        // Assert
        Assert.Equal(["Alpha", "Zeta"], listed.Select(item => item.Term));
    }

    [Fact]
    public void ListWithEmptyTouchesReturnsEveryActiveTerm()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Alpha", "scoped", scope: ["src/a"]);

        // Act
        IReadOnlyList<GlossaryTerm> listed = store.List(touches: []);

        // Assert
        Assert.Single(listed);
    }

    [Fact]
    public void SeedCreatesEmptyGlossaryOnlyWhenMissing()
    {
        // Arrange
        FleetGlossary store = Store();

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
        FleetGlossary store = Store();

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
        FleetException error = Assert.Throws<FleetException>(() => Store().Load());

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
        GlossaryBook book = Store().Load();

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
        Stream held = TestFiles.FileSystem.OpenExclusive(Path.Combine(_root, ".fleet", FleetRoot.GlossaryLockName));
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
        using Stream held = TestFiles.FileSystem.OpenExclusive(Path.Combine(_root, ".fleet", FleetRoot.GlossaryLockName));
        TestClock clock = TestClocks.Fixed("2026-01-02T03:04:05Z");

        // Act
        Exception error = Record.Exception(() => Store(clock).Add("Order", "d"));

        // Assert
        Assert.IsType<IOException>(error, exactMatch: false);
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

    [Fact]
    public void BriefRendersGlobalAndInScopeActiveTermsOnly()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Zeta", "global term");
        store.Add("Alpha", "in scope", ["a1"], ["src/"]);
        store.Add("Beta", "out of scope", [], ["docs/"]);
        store.Add("Gone", "archived");
        store.Archive("Gone");

        // Act
        var brief = store.Brief(["src/Core.cs"]);

        // Assert
        Assert.Equal("GLOSSARY:\n- Alpha: in scope (avoid: a1)\n- Zeta: global term", brief);
    }

    [Fact]
    public void BriefWithoutTermsReturnsNoneDefinedLine()
    {
        // Arrange
        FleetGlossary store = Store();

        // Act
        var brief = store.Brief(null);

        // Assert
        Assert.Equal("GLOSSARY: none defined", brief);
    }

    [Fact]
    public void BriefLeavesTheGlossaryFileByteIdentical()
    {
        // Arrange
        FleetGlossary store = Store();
        store.Add("Order", "d", ["basket"], ["src/"]);
        var before = File.ReadAllBytes(FleetRoot.GlossaryPath(_root));

        // Act
        _ = store.Brief(["src/x.cs"]);

        // Assert
        Assert.Equal(before, File.ReadAllBytes(FleetRoot.GlossaryPath(_root)));
    }

    [Fact]
    public void BriefPortReturnsTheRenderedBlock()
    {
        // Arrange
        Store().Add("Order", "d");
        var port = new OcFleet.Engine.FleetGlossaryPort(_root, TestClocks.Fixed("2026-01-02T03:04:05Z"), TestFiles.FileSystem);

        // Act
        var brief = port.Brief(null);

        // Assert
        Assert.Equal("GLOSSARY:\n- Order: d", brief);
    }

    [Fact]
    public void FailedReplaceRemovesTempFileAndRethrowsOriginalError()
    {
        // Arrange
        var failure = new InvalidOperationException("move failed");
        var store = new FleetGlossary(_root, TestClocks.Fixed("2026-01-02T03:04:05Z"), new FailingMoveFileSystem(failure));

        // Act
        Exception error = Record.Exception(() => store.Add("Order", "d"));

        // Assert
        Assert.Same(failure, error);
        Assert.False(File.Exists(FleetRoot.GlossaryPath(_root) + ".tmp"));
    }

    [Fact]
    public void FailedReplaceStillRetriesIoErrorsAfterCleaningTempFile()
    {
        // Arrange
        var failure = new IOException("move failed");
        var fileSystem = new FailingMoveFileSystem(failure);
        TestClock clock = TestClocks.Fixed("2026-01-02T03:04:05Z");
        var store = new FleetGlossary(_root, clock, fileSystem);

        // Act
        Exception error = Record.Exception(() => store.Add("Order", "d"));

        // Assert
        Assert.Same(failure, error);
        Assert.Equal(60, fileSystem.MoveAttempts);
        Assert.False(File.Exists(FleetRoot.GlossaryPath(_root) + ".tmp"));
    }

    [Fact]
    public void FailedReplaceWithFailingCleanupStillRethrowsOriginalError()
    {
        // Arrange
        var failure = new InvalidOperationException("move failed");
        var fileSystem = new FailingMoveFileSystem(failure) { DeleteFailure = new UnauthorizedAccessException("delete failed") };
        var store = new FleetGlossary(_root, TestClocks.Fixed("2026-01-02T03:04:05Z"), fileSystem);

        // Act
        Exception error = Record.Exception(() => store.Add("Order", "d"));

        // Assert
        Assert.Same(failure, error);
    }

    private sealed class FailingMoveFileSystem(Exception moveFailure) : IFleetFileSystem
    {
        private readonly IFleetFileSystem _inner = TestFiles.FileSystem;

        public int MoveAttempts { get; private set; }

        public Exception? DeleteFailure { get; init; }

        public void Move(string source, string destination)
        {
            MoveAttempts++;
            throw moveFailure;
        }

        public void DeleteFile(string path)
        {
            if (DeleteFailure is not null)
            {
                throw DeleteFailure;
            }

            _inner.DeleteFile(path);
        }

        public bool FileExists(string path) => _inner.FileExists(path);

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public string ReadAllText(string path) => _inner.ReadAllText(path);

        public string ReadAllText(string path, System.Text.Encoding encoding) => _inner.ReadAllText(path, encoding);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public void WriteAllText(string path, string contents) => _inner.WriteAllText(path, contents);

        public void WriteAllText(string path, string contents, System.Text.Encoding encoding) =>
            _inner.WriteAllText(path, contents, encoding);

        public void AppendAllText(string path, string contents, System.Text.Encoding encoding) =>
            _inner.AppendAllText(path, contents, encoding);

        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);

        public byte[] ReadAllBytesShared(string path) => _inner.ReadAllBytesShared(path);

        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);

        public void MoveWithoutOverwrite(string source, string destination) =>
            _inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) => _inner.MoveDirectory(source, destination);

        public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public string NewTemporaryPath(string prefix, string extension) => _inner.NewTemporaryPath(prefix, extension);

        public IReadOnlyList<string> GetFileSystemEntries(string path) => _inner.GetFileSystemEntries(path);

        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);

        public Stream OpenExclusive(string path) => _inner.OpenExclusive(path);

        public int ProcessId => _inner.ProcessId;

        public string NewLine => _inner.NewLine;

        public string HomeDirectory => _inner.HomeDirectory;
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
