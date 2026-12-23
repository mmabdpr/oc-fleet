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
}

public sealed class LoopLifecycleStateTests
{
    [Fact]
    public void RestoreRetainsPlacementAndCandidate()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b"));

        var lifecycle = new LoopLifecycle(store);

        Assert.Equal(("ses_a", "ses_b"), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void RestoreOfEmptyStoreHasNeitherField()
    {
        var store = new RecordingLifecycleStore();

        var lifecycle = new LoopLifecycle(store);

        Assert.Equal((null, null), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void RestoreTreatsBlankFieldsAsAbsent()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("  ", ""));

        var lifecycle = new LoopLifecycle(store);

        Assert.Equal((null, null), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void TransitionSetsBothFieldsAndTrimsThem()
    {
        var lifecycle = new LoopLifecycle(new RecordingLifecycleStore());

        var applied = lifecycle.Transition(null, " ses_a ", " ses_b ");

        Assert.True(applied);
        Assert.Equal(("ses_a", "ses_b"), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void TransitionClearsTheCandidate()
    {
        var lifecycle = new LoopLifecycle(new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b")));

        var applied = lifecycle.Transition("ses_a", "ses_a", null);

        Assert.True(applied);
        Assert.Equal(("ses_a", null), (lifecycle.Placement, lifecycle.Candidate));
    }

    [Fact]
    public void StaleExpectationChangesNeitherField()
    {
        var lifecycle = new LoopLifecycle(new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b")));

        var applied = lifecycle.Transition("ses_old", "ses_x", "ses_y");

        Assert.False(applied);
        Assert.Equal(("ses_a", "ses_b"), (lifecycle.Placement, lifecycle.Candidate));
    }
}

public sealed class LoopLifecycleCollaborationTests
{
    [Fact]
    public void RestoreReadsOnceAndNeverWrites()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b"));

        _ = new LoopLifecycle(store);

        Assert.Equal((1, 0), (store.Reads, store.Saves.Count));
    }

    [Fact]
    public void EachTransitionSavesBothFieldsInOneCheckpoint()
    {
        var store = new RecordingLifecycleStore();
        var lifecycle = new LoopLifecycle(store);

        lifecycle.Transition(null, "ses_a", "ses_b");

        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", "ses_b")], store.Saves);
    }

    [Fact]
    public void ClearingTheCandidateStillSavesThePlacement()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b"));
        var lifecycle = new LoopLifecycle(store);

        lifecycle.Transition("ses_a", "ses_a", null);

        Assert.Equal([new LoopLifecycleCheckpoint("ses_a", null)], store.Saves);
    }

    [Fact]
    public void StaleTransitionWritesNothing()
    {
        var store = new RecordingLifecycleStore(new LoopLifecycleCheckpoint("ses_a", "ses_b"));
        var lifecycle = new LoopLifecycle(store);

        lifecycle.Transition("ses_old", "ses_x", "ses_y");

        Assert.Empty(store.Saves);
    }

    [Fact]
    public void FailedSaveLeavesTheInMemoryStateUnchanged()
    {
        var lifecycle = new LoopLifecycle(new ThrowingSaveStore());

        var failure = Record.Exception(() => lifecycle.Transition(null, "ses_a", "ses_b"));

        Assert.IsType<IOException>(failure);
        Assert.Equal((null, null), (lifecycle.Placement, lifecycle.Candidate));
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
    public void LegacyRecordWithoutCandidateNeverSelectsAReplacement()
    {
        Directory.CreateDirectory(FleetRoot.LoopDir(_root));
        File.WriteAllText(FilePath, "{\"placement\":\"ses_a\"}");
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        var read = store.Read();

        Assert.Equal(new LoopLifecycleCheckpoint("ses_a", null), read);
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
    public void SaveRoundTripsBothFieldsAndLeavesNoTemporaryFile()
    {
        var store = new FileLoopLifecycleStore(_root, TestFiles.FileSystem);

        store.Save(new LoopLifecycleCheckpoint("ses_a", "ses_b"));

        Assert.Equal(
            (new LoopLifecycleCheckpoint("ses_a", "ses_b"), 1),
            (store.Read(), Directory.GetFiles(FleetRoot.LoopDir(_root)).Length));
    }

    [Fact]
    public void ReloadThroughARealStoreRetainsBothFieldsAndStaleSwapChangesNeither()
    {
        var first = new LoopLifecycle(new FileLoopLifecycleStore(_root, TestFiles.FileSystem));
        first.Transition(null, "ses_a", "ses_b");
        var reloaded = new LoopLifecycle(new FileLoopLifecycleStore(_root, TestFiles.FileSystem));

        var applied = reloaded.Transition("ses_old", "ses_x", null);

        Assert.False(applied);
        Assert.Equal(("ses_a", "ses_b"), (reloaded.Placement, reloaded.Candidate));
    }
}
