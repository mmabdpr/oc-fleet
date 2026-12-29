using OcFleet.Core;
using OcFleet.Core.Engine;

namespace OcFleet.Tests;

/// <summary>Owned in-memory store double that records every call (collaboration).</summary>
internal sealed class RecordingLifecycleStore(LoopLifecycleCheckpoint? initial = null) : ILoopLifecycleStore
{
    public List<LoopLifecycleCheckpoint> Saves { get; } = [];

    public int Reads { get; private set; }

    public LoopLifecycleCheckpoint Read()
    {
        Reads++;
        return initial ?? new LoopLifecycleCheckpoint();
    }

    public void Save(LoopLifecycleCheckpoint checkpoint) => Saves.Add(checkpoint);

    public LoopLifecycle Open() => new(this, this);
}

public sealed class LoopLifecycleStateTests
{
    [Fact]
    public void RestoreRetainsPlacementCandidateAndGeneration()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 4));

        LoopLifecycle lifecycle = store.Open();

        Assert.Equal(("ses_a", "ses_b", 4L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void RestoreOfEmptyStoreHasNeitherField()
    {
        var store = new RecordingLifecycleStore();

        LoopLifecycle lifecycle = store.Open();

        Assert.Equal((null, null, 0L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void RestoreTreatsBlankFieldsAsAbsent()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("  ", ""));

        LoopLifecycle lifecycle = store.Open();

        Assert.Equal((null, null), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void TransitionSetsBothFieldsTrimsThemAndAdvancesTheGeneration()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();

        var applied = lifecycle.Transition(0, " ses_a ", " ses_b ");

        Assert.True(applied);
        Assert.Equal(("ses_a", "ses_b", 1L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void TransitionClearsTheCandidate()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 1)).Open();

        var applied = lifecycle.Transition(1, "ses_a", null);

        Assert.True(applied);
        Assert.Equal(("ses_a", null), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void StaleExpectationChangesNeitherField()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 3)).Open();

        var applied = lifecycle.Transition(2, "ses_x", "ses_y");

        Assert.False(applied);
        Assert.Equal(("ses_a", "ses_b", 3L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void HolderOfTheOldViewCannotOverwriteAfterThePlacementReturnsToTheSameSession()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();
        lifecycle.Transition(0, "ses_a", null);
        var staleView = lifecycle.Generation;
        lifecycle.Transition(1, "ses_b", null);
        lifecycle.Transition(2, "ses_a", "ses_c");

        var applied = lifecycle.Transition(staleView, "ses_x", null);

        Assert.False(applied);
        Assert.Equal(("ses_a", "ses_c"), (lifecycle.Placement, lifecycle.Candidate));
    }
}

public sealed class LoopLifecycleCollaborationTests
{
    [Fact]
    public void RestoreReadsOnceAndNeverWrites()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b"));

        _ = store.Open();

        Assert.Equal((1, 0), (store.Reads, store.Saves.Count));
    }

    [Fact]
    public void ReadingTheStateNeverReadsAgainOrSaves()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 2));
        LoopLifecycle lifecycle = store.Open();

        _ = (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation);

        Assert.Equal((1, 0), (store.Reads, store.Saves.Count));
    }

    [Fact]
    public void EachTransitionSavesBothFieldsInOneCheckpoint()
    {
        var store = new RecordingLifecycleStore();
        LoopLifecycle lifecycle = store.Open();

        lifecycle.Transition(0, "ses_a", "ses_b");

        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", "ses_b", 1)], store.Saves);
    }

    [Fact]
    public void ClearingTheCandidateStillSavesThePlacement()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 1));
        LoopLifecycle lifecycle = store.Open();

        lifecycle.Transition(1, "ses_a", null);

        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", null, 2)], store.Saves);
    }

    [Fact]
    public void StaleTransitionWritesNothing()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 3));
        LoopLifecycle lifecycle = store.Open();

        lifecycle.Transition(1, "ses_x", "ses_y");

        Assert.Empty(store.Saves);
    }

    [Fact]
    public void FailedSaveLeavesTheInMemoryStateUnchanged()
    {
        var store = new ThrowingSaveStore();
        var lifecycle = new LoopLifecycle(store, store);

        Exception failure = Record.Exception(() => lifecycle.Transition(0, "ses_a", "ses_b"));

        Assert.IsType<IOException>(failure);
        Assert.Equal((null, null, 0L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    private sealed class ThrowingSaveStore : ILoopLifecycleStore
    {
        public LoopLifecycleCheckpoint Read() => new();

        public void Save(LoopLifecycleCheckpoint checkpoint) => throw new IOException("disk full");
    }
}

public sealed class FileLoopLifecycleStoreContractTests : IDisposable
{
    private const string CorruptDiagnostic =
        "loop/lifecycle.json is corrupt; repair it and restart the engine";

    private readonly string _root = Directory.CreateTempSubdirectory("lifecycle").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string FilePath => Path.Combine(FleetRoot.LoopDir(_root), "lifecycle.json");

    [Fact]
    public void MissingFileReadsAsEmpty()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        LoopLifecycleCheckpoint read = store.Read();

        Assert.Equal(new LoopLifecycleCheckpoint(), read);
        Assert.Null(read.Diagnostic);
    }

    [Fact]
    public void LegacyRecordWithoutCandidateOrGenerationNeverSelectsAReplacement()
    {
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(FilePath, "{\"placement\":\"ses_a\"}");
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        LoopLifecycleCheckpoint read = store.Read();

        Assert.Equal(new LoopLifecycleCheckpoint("ses_a", null, 0), read);
        Assert.Null(read.Diagnostic);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{\"placement\":123}")]
    [InlineData("{\"generation\":\"abc\"}")]
    [InlineData("{\"fenced\":\"ses_a\"}")]
    public void CorruptRecordReportsDiagnosticAndIsPreserved(string content)
    {
        // Arrange
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(FilePath, content);
        byte[] before = File.ReadAllBytes(FilePath);
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        // Act
        LoopLifecycleCheckpoint read = store.Read();

        // Assert
        Assert.Equal(new LoopLifecycleCheckpoint { Diagnostic = CorruptDiagnostic }, read);
        Assert.True(before.SequenceEqual(File.ReadAllBytes(FilePath)));
    }

    [Fact]
    public void CorruptFileReadUsesOnlyTheReadPort()
    {
        // Arrange
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(FilePath, "not json");
        var files = new RecordingFileSystem();
        var store = new FileLoopLifecycleStore(_root, files);

        // Act
        LoopLifecycleCheckpoint read = store.Read();

        // Assert
        Assert.Equal(CorruptDiagnostic, read.Diagnostic);
        Assert.Equal([$"read:{FilePath}"], files.Calls);
    }

    [Fact]
    public void StoredDiagnosticFieldIsIgnored()
    {
        // Arrange
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(FilePath, "{\"placement\":\"ses_a\",\"diagnostic\":\"injected\"}");
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        // Act
        LoopLifecycleCheckpoint read = store.Read();

        // Assert
        Assert.Null(read.Diagnostic);
        Assert.Equal("ses_a", read.Placement);
    }

    [Fact]
    public void MissingFileStillWritesThroughTheLifecycle()
    {
        // Arrange
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);
        var lifecycle = new LoopLifecycle(store, store);

        // Act
        var applied = lifecycle.Transition(0, "ses_a", null);

        // Assert
        Assert.True(applied);
        LoopLifecycleCheckpoint reloaded = store.Read();
        Assert.Equal(("ses_a", 1L, null), (reloaded.Placement, reloaded.Generation, reloaded.Diagnostic));
    }

    [Fact]
    public void LegacyFileStillWritesThroughTheLifecycle()
    {
        // Arrange
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(FilePath, "{\"placement\":\"ses_a\",\"generation\":2}");
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);
        var lifecycle = new LoopLifecycle(store, store);

        // Act
        var applied = lifecycle.Transition(2, "ses_b", null);

        // Assert
        Assert.True(applied);
        LoopLifecycleCheckpoint reloaded = store.Read();
        Assert.Equal(("ses_b", 3L, null), (reloaded.Placement, reloaded.Generation, reloaded.Diagnostic));
    }

    [Fact]
    public void SaveRoundTripsEveryField()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        store.Save(new LoopLifecycleCheckpoint("ses_a", "ses_b", 7));

        LoopLifecycleCheckpoint read = store.Read();
        Assert.Equal(new LoopLifecycleCheckpoint("ses_a", "ses_b", 7), read);
        Assert.Null(read.Diagnostic);
    }

    [Fact]
    public void SavedLifecycleFileHasNoDiagnosticKey()
    {
        // Arrange
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);
        var lifecycle = new LoopLifecycle(store, store);

        // Act
        _ = lifecycle.Transition(0, "ses_a", null);

        // Assert
        Assert.DoesNotContain("\"diagnostic\"", File.ReadAllText(FilePath), StringComparison.OrdinalIgnoreCase);
        Assert.Null(store.Read().Diagnostic);
    }

    [Fact]
    public void SavingACheckpointNeverPersistsItsDiagnostic()
    {
        // Arrange
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        // Act
        store.Save(new LoopLifecycleCheckpoint("ses_a", null, 1) { Diagnostic = "ignored" });

        // Assert
        Assert.DoesNotContain("diagnostic", File.ReadAllText(FilePath), StringComparison.OrdinalIgnoreCase);
        Assert.Null(store.Read().Diagnostic);
    }

    [Fact]
    public void SaveRoundTripsTheFencedList()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        store.Save(new LoopLifecycleCheckpoint("ses_a", null, 3, null, ["ses_old", "ses_older"]));

        Assert.Equal(["ses_old", "ses_older"], store.Read().Fenced);
    }

    [Fact]
    public void SaveWritesATemporaryFileThenMovesItIntoPlace()
    {
        var files = new RecordingFileSystem();
        var store = new FileLoopLifecycleStore(_root, files);

        store.Save(new LoopLifecycleCheckpoint("ses_a", "ses_b", 1));

        var calls = files.Calls
            .Where(c => c.StartsWith("write:", StringComparison.Ordinal) || c.StartsWith("move:", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(
            (2, true, true, 1),
            (calls.Count,
                calls[0].EndsWith(".tmp", StringComparison.Ordinal),
                calls[1].StartsWith("move:", StringComparison.Ordinal),
                Directory.GetFiles(FleetRoot.LoopDir(_root)).Length));
    }
}

public sealed class LoopLifecycleRealStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lifecycle-real").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ReloadThroughARealStoreRetainsPlacementCandidateAndGeneration()
    {
        LoopLifecycle first = Open();
        first.Transition(0, "ses_a", "ses_b");

        LoopLifecycle reloaded = Open();

        Assert.Equal(("ses_a", "ses_b", 1L), (reloaded.Placement, reloaded.Candidate, reloaded.Generation));
    }

    private LoopLifecycle Open()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);
        return new LoopLifecycle(store, store);
    }
}

/// <summary>State-based unit tests for the create reservation.</summary>
public sealed class LoopLifecycleCreateFenceStateTests
{
    [Fact]
    public void ReserveStoresTheIdAndReturnsTheAdvancedGeneration()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();

        var generation = lifecycle.Reserve(0, " create_1 ");

        Assert.Equal((1L, "create_1", 1L), (generation, lifecycle.PendingCreate, lifecycle.Generation));
    }

    [Fact]
    public void ReserveWithAStaleGenerationIsRefused()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(Generation: 3)).Open();

        var generation = lifecycle.Reserve(2, "create_1");

        Assert.Equal((null, null), (generation, lifecycle.PendingCreate));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ReserveOfABlankIdIsRefused(string id)
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();

        var generation = lifecycle.Reserve(0, id);

        Assert.Equal((null, 0L), (generation, lifecycle.Generation));
    }

    [Fact]
    public void ReserveWhileAnotherCreateIsUnresolvedIsRefused()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(Generation: 1, PendingCreate: "create_1")).Open();

        var generation = lifecycle.Reserve(1, "create_2");

        Assert.Equal((null, "create_1"), (generation, lifecycle.PendingCreate));
    }

    [Fact]
    public void ResolveRecordsTheCandidateAndClearsTheReservation()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", null, 1, "create_1")).Open();

        var applied = lifecycle.Resolve(1, "create_1", " ses_new ");

        Assert.True(applied);
        Assert.Equal(("ses_a", "ses_new", null, 2L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.PendingCreate, lifecycle.Generation));
    }

    [Fact]
    public void ResolveOfAnotherIdOrBlankCandidateChangesNothing()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(null, null, 1, "create_1")).Open();

        (bool, bool) results = (lifecycle.Resolve(1, "create_2", "ses_x"), lifecycle.Resolve(1, "create_1", " "));

        Assert.Equal((false, false, "create_1", 1L), (results.Item1, results.Item2, lifecycle.PendingCreate, lifecycle.Generation));
    }

    [Fact]
    public void ResolveWithoutAReservationChangesNothing()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();

        var applied = lifecycle.Resolve(0, "create_1", "ses_x");

        Assert.False(applied);
    }

    [Fact]
    public void ReleaseClearsOnlyTheMatchingReservation()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(null, null, 1, "create_1")).Open();

        var wrong = lifecycle.Release(1, "create_2");
        var right = lifecycle.Release(1, "create_1");

        Assert.Equal((false, true, null), (wrong, right, lifecycle.PendingCreate));
    }

    [Fact]
    public void TransitionKeepsTheReservation()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", null, 1, "create_1")).Open();

        lifecycle.Transition(1, "ses_b", null);

        Assert.Equal(("ses_b", "create_1"), (lifecycle.Placement, lifecycle.PendingCreate));
    }

    [Fact]
    public void RestoreTreatsABlankReservationAsAbsent()
    {
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(PendingCreate: "  ")).Open();

        Assert.Null(lifecycle.PendingCreate);
    }
}

/// <summary>Collaboration tests for the create fence with recording ports and a fake host.</summary>
public sealed class LoopLifecycleCreateFenceCollaborationTests
{
    /// <summary>Owned fake of the host session port: records every create and probe.</summary>
    private sealed class FakeHost
    {
        public List<string> Creates { get; } = [];

        public int Probes { get; private set; }

        public string Create(string id)
        {
            Creates.Add(id);
            return $"ses_for_{id}";
        }

        public bool Probe()
        {
            Probes++;
            return false;
        }
    }

    /// <summary>Records the order of persistence against host effects.</summary>
    private sealed class OrderedStore(List<string> log) : ILoopLifecycleStore
    {
        public LoopLifecycleCheckpoint Read() => new();

        public void Save(LoopLifecycleCheckpoint checkpoint) => log.Add($"save:{checkpoint.PendingCreate ?? "none"}");
    }

    [Fact]
    public void ReservePersistsBeforeTheHostCreate()
    {
        var log = new List<string>();
        var store = new OrderedStore(log);
        var lifecycle = new LoopLifecycle(store, store);

        lifecycle.Reserve(0, "create_1");
        log.Add("host:create_1");

        Assert.Equal(["save:create_1", "host:create_1"], log);
    }

    [Fact]
    public void DelayedSuccessAfterTakeoverAdmitsNoSecondCreateAndKeepsTheFirstId()
    {
        var host = new FakeHost();
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();
        var reserved = lifecycle.Reserve(0, "create_1")!.Value;
        var created = host.Create("create_1");
        lifecycle.Transition(lifecycle.Generation, "ses_takeover", null);

        var resolved = lifecycle.Resolve(reserved, "create_1", created);
        var second = lifecycle.Reserve(lifecycle.Generation, "create_2");

        Assert.Equal((false, null, "create_1", null, 1),
            (resolved, second, lifecycle.PendingCreate, lifecycle.Candidate, host.Creates.Count));
    }

    [Fact]
    public void UnresolvedReservationSurvivesAReloadAndANotFoundProbe()
    {
        var root = Directory.CreateTempSubdirectory("lifecycle-fence").FullName;
        try
        {
            var host = new FakeHost();
            LoopLifecycle first = Open(root);
            first.Reserve(0, "create_1");
            LoopLifecycle reloaded = Open(root);

            var found = host.Probe();
            var second = reloaded.Reserve(reloaded.Generation, "create_2");

            Assert.Equal((false, null, "create_1", 1), (found, second, reloaded.PendingCreate, host.Probes));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void StatusReadMakesNoSaveHostCallOrProbe()
    {
        var host = new FakeHost();
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 2, "create_1"));
        LoopLifecycle lifecycle = store.Open();

        _ = (lifecycle.Placement, lifecycle.Candidate, lifecycle.PendingCreate, lifecycle.Generation);

        Assert.Equal((0, 0, 0), (store.Saves.Count, host.Creates.Count, host.Probes));
    }

    [Fact]
    public void StaleReserveOrResolveSavesNothing()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(null, null, 3, "create_1"));
        LoopLifecycle lifecycle = store.Open();

        lifecycle.Reserve(1, "create_2");
        lifecycle.Resolve(1, "create_1", "ses_x");
        lifecycle.Release(1, "create_1");

        Assert.Empty(store.Saves);
    }

    private static LoopLifecycle Open(string root)
    {
        var store = new FileLoopLifecycleStore(root, TestFiles.FileSystem);
        return new LoopLifecycle(store, store);
    }
}

public sealed class LoopLifecycleLegacyRecordTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lifecycle-legacy").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void LegacyJsonWithoutPendingCreateReadsAsNull()
    {
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(Path.Combine(FleetRoot.LoopDir(_root), "lifecycle.json"), "{\"placement\":\"ses_a\",\"generation\":2}");
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        LoopLifecycleCheckpoint read = store.Read();

        Assert.Equal(new LoopLifecycleCheckpoint("ses_a", null, 2, null), read);
    }

    [Fact]
    public void SaveRoundTripsThePendingCreate()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        store.Save(new LoopLifecycleCheckpoint(null, null, 1, "create_1"));

        Assert.Equal("create_1", store.Read().PendingCreate);
    }
}

/// <summary>State-based unit tests for clearing the replacement candidate under the generation fence.</summary>
public sealed class LoopLifecycleClearCandidateTests
{
    [Fact]
    public void ClearAtTheMatchingGenerationDropsOnlyTheCandidateAndAdvancesTheGeneration()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 3, "create_1"));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var cleared = lifecycle.ClearCandidate(3);

        // Assert
        Assert.True(cleared);
        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", null, 4, "create_1")], store.Saves);
        Assert.Equal(("ses_a", null, 4L, "create_1"), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation, lifecycle.PendingCreate));
    }

    [Fact]
    public void ClearAtAStaleGenerationChangesAndWritesNothing()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 3));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var cleared = lifecycle.ClearCandidate(2);

        // Assert
        Assert.False(cleared);
        Assert.Empty(store.Saves);
        Assert.Equal(("ses_b", 3L), (lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void ClearWithoutAStoredCandidateChangesAndWritesNothing()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", null, 3));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var cleared = lifecycle.ClearCandidate(3);

        // Assert
        Assert.False(cleared);
        Assert.Empty(store.Saves);
        Assert.Equal(3L, lifecycle.Generation);
    }

    [Fact]
    public void ARestoredLifecycleShowsTheClearedCandidate()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 1));
        _ = store.Open().ClearCandidate(1);
        List<LoopLifecycleCheckpoint> saves = store.Saves;
        LoopLifecycleCheckpoint saved = saves.Count == 1 ? saves[0] : new LoopLifecycleCheckpoint();

        // Act
        LoopLifecycle restored = new RecordingLifecycleStore(saved).Open();

        // Assert
        Assert.Single(saves);
        Assert.Equal((null, 2L), (restored.Candidate, restored.Generation));
    }
}

/// <summary>Test kind: state-based unit tests of the retired-session fence.</summary>
public sealed class LoopLifecycleFenceTests
{
    [Fact]
    public void FenceRetiresThePlacementAndCandidateAndPersistsInOneWrite()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_a", 2));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var fenced = lifecycle.Fence(" ses_a ");

        // Assert
        Assert.True(fenced);
        Assert.Equal((null, null, 3L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
        Assert.Equal(["ses_a"], store.Saves.Single().Fenced);
        Assert.True(lifecycle.IsFenced("ses_a"));
    }

    [Fact]
    public void FenceKeepsAnUnrelatedPlacementAndCandidate()
    {
        // Arrange
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 0)).Open();

        // Act
        _ = lifecycle.Fence("ses_old");

        // Assert
        Assert.Equal(("ses_a", "ses_b"), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void FencingTheSameSessionAgainIsANoOp()
    {
        // Arrange
        var store = new RecordingLifecycleStore();
        LoopLifecycle lifecycle = store.Open();
        _ = lifecycle.Fence("ses_a");

        // Act
        var again = lifecycle.Fence("ses_a");

        // Assert
        Assert.False(again);
        Assert.Single(store.Saves);
    }

    [Fact]
    public void FencingABlankSessionIsANoOp()
    {
        // Arrange
        var store = new RecordingLifecycleStore();
        LoopLifecycle lifecycle = store.Open();

        // Act
        var blank = lifecycle.Fence("  ");

        // Assert
        Assert.False(blank);
        Assert.Empty(store.Saves);
    }

    [Fact]
    public void PlaceStoresTheReplacementSession()
    {
        // Arrange
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();
        _ = lifecycle.Fence("ses_old");

        // Act
        var placed = lifecycle.Place("ses_new");

        // Assert
        Assert.True(placed);
        Assert.Equal("ses_new", lifecycle.Placement);
    }

    [Fact]
    public void PlaceRefusesAFencedSession()
    {
        // Arrange
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();
        _ = lifecycle.Fence("ses_old");

        // Act
        var refused = lifecycle.Place("ses_old");

        // Assert
        Assert.False(refused);
    }

    [Fact]
    public void PlaceRefusesABlankSession()
    {
        // Arrange
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();

        // Act
        var blank = lifecycle.Place(" ");

        // Assert
        Assert.False(blank);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("ses_x")]
    public void IsFencedIsFalseForBlankNullAndUnknownSessions(string? session)
    {
        // Arrange
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();

        // Act
        var fenced = lifecycle.IsFenced(session);

        // Assert
        Assert.False(fenced);
    }

    [Fact]
    public void FencedListIsRestoredCleanedAndBoundedToTheCapacity()
    {
        // Arrange
        var stored = Enumerable.Range(0, LoopLifecycle.FencedCapacity + 5).Select(i => $"ses_{i}").Append(" ").Append("ses_70").ToArray();
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(Fenced: stored)).Open();

        // Act
        IReadOnlyList<string> kept = lifecycle.Fenced;

        // Assert
        Assert.Equal(LoopLifecycle.FencedCapacity, kept.Count);
        Assert.False(lifecycle.IsFenced("ses_0"));
        Assert.True(lifecycle.IsFenced("ses_70"));
    }

    [Fact]
    public void FenceDropsTheOldestEntryBeyondTheCapacity()
    {
        // Arrange
        var stored = Enumerable.Range(0, LoopLifecycle.FencedCapacity).Select(i => $"ses_{i}").ToArray();
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(Fenced: stored)).Open();

        // Act
        _ = lifecycle.Fence("ses_new");

        // Assert
        Assert.False(lifecycle.IsFenced("ses_0"));
        Assert.True(lifecycle.IsFenced("ses_new"));
    }
}

/// <summary>Test kind: state-based unit test of placement on a lifecycle that never fenced a session.</summary>
public sealed class LoopLifecyclePlaceWithoutFenceTests
{
    [Fact]
    public void PlaceStoresTheSessionWhenNothingWasEverFenced()
    {
        // Arrange
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();

        // Act
        var placed = lifecycle.Place("ses_new");

        // Assert
        Assert.True(placed);
        Assert.Equal("ses_new", lifecycle.Placement);
    }
}

// Test kind: state-based unit tests for the quota stop intent journal.
public sealed class LoopLifecycleQuotaStopStateTests
{
    [Fact]
    public void RecordStoresTheTrimmedIntentAndAdvancesTheGeneration()
    {
        // Arrange
        LoopLifecycle lifecycle = new RecordingLifecycleStore().Open();

        // Act
        var generation = lifecycle.RecordQuotaStop(0, " stop_1 ", " ses_a ");

        // Assert
        Assert.Equal((1L, new QuotaStopIntent("stop_1", "ses_a"), 1L), (generation, lifecycle.PendingQuotaStop, lifecycle.Generation));
    }

    [Fact]
    public void RecordWithAStaleGenerationIsRefusedAndWritesNothing()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(Generation: 3));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var generation = lifecycle.RecordQuotaStop(2, "stop_1", "ses_a");

        // Assert
        Assert.Equal((null, null, 0), (generation, lifecycle.PendingQuotaStop, store.Saves.Count));
    }

    [Theory]
    [InlineData("", "ses_a")]
    [InlineData("  ", "ses_a")]
    [InlineData("stop_1", "")]
    [InlineData("stop_1", " ")]
    public void RecordWithABlankIdOrSessionIsRefusedAndWritesNothing(string id, string session)
    {
        // Arrange
        var store = new RecordingLifecycleStore();
        LoopLifecycle lifecycle = store.Open();

        // Act
        var generation = lifecycle.RecordQuotaStop(0, id, session);

        // Assert
        Assert.Equal((null, null, 0), (generation, lifecycle.PendingQuotaStop, store.Saves.Count));
    }

    [Fact]
    public void RecordWhileAnIntentIsPendingIsRefusedEvenForTheSameId()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(Generation: 1, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var generation = lifecycle.RecordQuotaStop(1, "stop_1", "ses_a");

        // Assert
        Assert.Equal((null, 0), (generation, store.Saves.Count));
    }

    [Fact]
    public void AckClearsTheMatchingIntentAndKeepsEveryOtherField()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 4, "create_1", PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var acked = lifecycle.AckQuotaStop(4, " stop_1 ");

        // Assert
        Assert.True(acked);
        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", "ses_b", 5, "create_1")], store.Saves);
    }

    [Fact]
    public void AckWithAStaleGenerationChangesNothing()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(Generation: 4, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var acked = lifecycle.AckQuotaStop(3, "stop_1");

        // Assert
        Assert.Equal((false, new QuotaStopIntent("stop_1", "ses_a"), 0), (acked, lifecycle.PendingQuotaStop, store.Saves.Count));
    }

    [Theory]
    [InlineData("stop_9")]
    [InlineData(" ")]
    public void AckForAnotherOrBlankIdChangesNothing(string id)
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(Generation: 4, PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a")));
        LoopLifecycle lifecycle = store.Open();

        // Act
        var acked = lifecycle.AckQuotaStop(4, id);

        // Assert
        Assert.Equal((false, 0), (acked, store.Saves.Count));
    }

    [Fact]
    public void AckWithNoPendingIntentIsAnIdempotentNoWrite()
    {
        // Arrange
        var store = new RecordingLifecycleStore();
        LoopLifecycle lifecycle = store.Open();

        // Act
        var acked = lifecycle.AckQuotaStop(0, "stop_1");

        // Assert
        Assert.Equal((false, 0), (acked, store.Saves.Count));
    }

    [Fact]
    public void RestoreDropsAnIntentWithABlankField()
    {
        // Arrange
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint(PendingQuotaStop: new QuotaStopIntent("stop_1", " ")));

        // Act
        LoopLifecycle lifecycle = store.Open();

        // Assert
        Assert.Null(lifecycle.PendingQuotaStop);
    }

    [Fact]
    public void TransitionKeepsThePendingIntent()
    {
        // Arrange
        LoopLifecycle lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a"))).Open();

        // Act
        lifecycle.Transition(0, "ses_b", null);

        // Assert
        Assert.Equal(new QuotaStopIntent("stop_1", "ses_a"), lifecycle.PendingQuotaStop);
    }
}

// Test kind: collaboration tests for corrupt lifecycle files through the
// owned lifecycle store and filesystem ports.
public sealed class LoopLifecycleCorruptFileCollaborationTests
{
    private const string CorruptDiagnostic =
        "loop/lifecycle.json is corrupt; repair it and restart the engine";

    private static readonly Dictionary<string, Action<LoopLifecycle, long>> Mutators = new(StringComparer.Ordinal)
    {
        ["Transition"] = (lifecycle, generation) => lifecycle.Transition(generation, "ses_x", null),
        ["Reserve"] = (lifecycle, generation) => lifecycle.Reserve(generation, "create_2"),
        ["Resolve"] = (lifecycle, generation) => lifecycle.Resolve(generation, "create_1", "ses_new"),
        ["Release"] = (lifecycle, generation) => lifecycle.Release(generation, "create_1"),
        ["ClearCandidate"] = (lifecycle, generation) => lifecycle.ClearCandidate(generation),
        ["Fence"] = (lifecycle, _) => lifecycle.Fence("ses_x"),
        ["Place"] = (lifecycle, _) => lifecycle.Place("ses_x"),
        ["RecordQuotaStop"] = (lifecycle, generation) => lifecycle.RecordQuotaStop(generation, "stop_2", "ses_b"),
        ["AckQuotaStop"] = (lifecycle, generation) => lifecycle.AckQuotaStop(generation, "stop_1"),
    };

    public static TheoryData<string, bool> CorruptMutators => BuildMutators();

    private static TheoryData<string, bool> BuildMutators()
    {
        var data = new TheoryData<string, bool>();
        foreach (var mutator in Mutators.Keys)
        {
            data.Add(mutator, false);
            data.Add(mutator, true);
        }

        return data;
    }

    private static void Mutate(LoopLifecycle lifecycle, string mutator, long generation) =>
        Mutators[mutator](lifecycle, generation);

    [Theory]
    [MemberData(nameof(CorruptMutators))]
    public void EveryMutatorRefusesWithoutSavingOnACorruptLifecycle(string mutator, bool stale)
    {
        // Arrange
        var store = new RecordingLifecycleStore(
            new LoopLifecycleCheckpoint("ses_a", "ses_b", 3, "create_1", ["ses_old"], PendingQuotaStop: new QuotaStopIntent("stop_1", "ses_a"))
            {
                Diagnostic = CorruptDiagnostic,
            });
        LoopLifecycle lifecycle = store.Open();
        long generation = stale ? 2 : 3;

        // Act
        FleetException error = Assert.Throws<FleetException>(() => Mutate(lifecycle, mutator, generation));

        // Assert
        Assert.Equal(("loop_lifecycle_corrupt", CorruptDiagnostic), (error.Code, error.Message));
        Assert.Empty(store.Saves);
        Assert.Equal(
            (CorruptDiagnostic, "ses_a", "ses_b", 3L, "create_1"),
            (lifecycle.Diagnostic, lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation, lifecycle.PendingCreate));
    }

    [Fact]
    public void CorruptDiagnosticIsExposedApartFromTheNormalizedState()
    {
        // Arrange
        var store = new RecordingLifecycleStore(
            new LoopLifecycleCheckpoint("ses_a", "ses_b", 3) { Diagnostic = CorruptDiagnostic });

        // Act
        LoopLifecycle lifecycle = store.Open();

        // Assert
        Assert.Equal(
            (CorruptDiagnostic, "ses_a", "ses_b", 3L),
            (lifecycle.Diagnostic, lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
        Assert.Equal((1, 0), (store.Reads, store.Saves.Count));
    }

    [Theory]
    [MemberData(nameof(CorruptMutators))]
    public void CorruptFileRefusesTheMutatorWithoutWritingOrChangingTheFile(string mutator, bool stale)
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("lifecycle-corrupt").FullName;
        try
        {
            Directory.CreateDirectory(FleetRoot.LoopDir(root));
            var path = Path.Combine(FleetRoot.LoopDir(root), "lifecycle.json");
            File.WriteAllText(path, "not json");
            byte[] before = File.ReadAllBytes(path);
            var files = new RecordingFileSystem();
            var store = new FileLoopLifecycleStore(root, files);
            LoopLifecycle lifecycle = new(store, store);
            long generation = stale ? 99 : 0;

            // Act
            FleetException error = Assert.Throws<FleetException>(() => Mutate(lifecycle, mutator, generation));

            // Assert
            Assert.Equal("loop_lifecycle_corrupt", error.Code);
            Assert.Contains("loop/lifecycle.json", error.Message, StringComparison.Ordinal);
            Assert.Contains("repair", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("restart", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(before.SequenceEqual(File.ReadAllBytes(path)));
            Assert.DoesNotContain(
                files.Calls,
                call => call.StartsWith("write:", StringComparison.Ordinal)
                    || call.StartsWith("move:", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

// Test kind: contract test for the file-backed journal.
public sealed class LoopLifecycleQuotaStopStoreContractTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lifecycle").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ThePendingIntentSurvivesAReload()
    {
        // Arrange
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);
        new LoopLifecycle(store, store).RecordQuotaStop(0, "stop_1", "ses_a");

        // Act
        var reloaded = new LoopLifecycle(store, store);

        // Assert
        Assert.Equal(new QuotaStopIntent("stop_1", "ses_a"), reloaded.PendingQuotaStop);
    }

    [Fact]
    public void AnAcknowledgedIntentIsGoneAfterAReloadAndTheGenerationAdvancedTwice()
    {
        // Arrange
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);
        var journal = new LoopLifecycle(store, store);
        journal.RecordQuotaStop(0, "stop_1", "ses_a");
        journal.AckQuotaStop(1, "stop_1");

        // Act
        var reloaded = new LoopLifecycle(store, store);

        // Assert
        Assert.Equal((null, 2L), (reloaded.PendingQuotaStop, reloaded.Generation));
    }

    [Fact]
    public void ALegacyRecordWithoutTheFieldReadsAsNoIntent()
    {
        // Arrange
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(Path.Combine(FleetRoot.LoopDir(_root), "lifecycle.json"), "{\"placement\":\"ses_a\",\"generation\":2}");
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        // Act
        var lifecycle = new LoopLifecycle(store, store);

        // Assert
        Assert.Null(lifecycle.PendingQuotaStop);
    }
}
