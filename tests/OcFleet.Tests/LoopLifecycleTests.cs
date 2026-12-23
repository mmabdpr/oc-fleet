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

        var lifecycle = store.Open();

        Assert.Equal(("ses_a", "ses_b", 4L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void RestoreOfEmptyStoreHasNeitherField()
    {
        var store = new RecordingLifecycleStore();

        var lifecycle = store.Open();

        Assert.Equal((null, null, 0L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void RestoreTreatsBlankFieldsAsAbsent()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("  ", ""));

        var lifecycle = store.Open();

        Assert.Equal((null, null), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void TransitionSetsBothFieldsTrimsThemAndAdvancesTheGeneration()
    {
        var lifecycle = new RecordingLifecycleStore().Open();

        var applied = lifecycle.Transition(0, " ses_a ", " ses_b ");

        Assert.True(applied);
        Assert.Equal(("ses_a", "ses_b", 1L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void TransitionClearsTheCandidate()
    {
        var lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 1)).Open();

        var applied = lifecycle.Transition(1, "ses_a", null);

        Assert.True(applied);
        Assert.Equal(("ses_a", null), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void StaleExpectationChangesNeitherField()
    {
        var lifecycle = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 3)).Open();

        var applied = lifecycle.Transition(2, "ses_x", "ses_y");

        Assert.False(applied);
        Assert.Equal(("ses_a", "ses_b", 3L), (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation));
    }

    [Fact]
    public void HolderOfTheOldViewCannotOverwriteAfterThePlacementReturnsToTheSameSession()
    {
        var lifecycle = new RecordingLifecycleStore().Open();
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
        var lifecycle = store.Open();

        _ = (lifecycle.Placement, lifecycle.Candidate, lifecycle.Generation);

        Assert.Equal((1, 0), (store.Reads, store.Saves.Count));
    }

    [Fact]
    public void EachTransitionSavesBothFieldsInOneCheckpoint()
    {
        var store = new RecordingLifecycleStore();
        var lifecycle = store.Open();

        lifecycle.Transition(0, "ses_a", "ses_b");

        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", "ses_b", 1)], store.Saves);
    }

    [Fact]
    public void ClearingTheCandidateStillSavesThePlacement()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 1));
        var lifecycle = store.Open();

        lifecycle.Transition(1, "ses_a", null);

        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", null, 2)], store.Saves);
    }

    [Fact]
    public void StaleTransitionWritesNothing()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b", 3));
        var lifecycle = store.Open();

        lifecycle.Transition(1, "ses_x", "ses_y");

        Assert.Empty(store.Saves);
    }

    [Fact]
    public void FailedSaveLeavesTheInMemoryStateUnchanged()
    {
        var store = new ThrowingSaveStore();
        var lifecycle = new LoopLifecycle(store, store);

        var failure = Record.Exception(() => lifecycle.Transition(0, "ses_a", "ses_b"));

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
    private readonly string _root = Directory.CreateTempSubdirectory("lifecycle").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string FilePath => Path.Combine(FleetRoot.LoopDir(_root), "lifecycle.json");

    [Fact]
    public void MissingFileReadsAsEmpty()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        var read = store.Read();

        Assert.Equal(new LoopLifecycleCheckpoint(), read);
    }

    [Fact]
    public void LegacyRecordWithoutCandidateOrGenerationNeverSelectsAReplacement()
    {
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(FilePath, "{\"placement\":\"ses_a\"}");
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        var read = store.Read();

        Assert.Equal(new LoopLifecycleCheckpoint("ses_a", null, 0), read);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    public void UnreadableRecordReadsAsEmpty(string content)
    {
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(FilePath, content);
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        var read = store.Read();

        Assert.Equal(new LoopLifecycleCheckpoint(), read);
    }

    [Fact]
    public void SaveRoundTripsEveryField()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        store.Save(new LoopLifecycleCheckpoint("ses_a", "ses_b", 7));

        Assert.Equal(new LoopLifecycleCheckpoint("ses_a", "ses_b", 7), store.Read());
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
        var first = Open();
        first.Transition(0, "ses_a", "ses_b");

        var reloaded = Open();

        Assert.Equal(("ses_a", "ses_b", 1L), (reloaded.Placement, reloaded.Candidate, reloaded.Generation));
    }

    private LoopLifecycle Open()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);
        return new LoopLifecycle(store, store);
    }
}
