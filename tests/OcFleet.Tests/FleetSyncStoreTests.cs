using System.Text;
using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class FleetSyncStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-sync-store-{Guid.NewGuid():N}");
    private readonly FleetSyncStore _store;

    public FleetSyncStoreTests()
    {
        Directory.CreateDirectory(_root);
        _store = new FleetSyncStore(_root, TestClocks.Real(), TestFiles.FileSystem);
    }

    [Fact]
    public void PathsAreExposedAndHasConfigTracksTheFile()
    {
        Assert.Equal(FleetRoot.SyncConfigPath(_root), _store.ConfigPath);
        Assert.Equal(FleetRoot.SyncLinksPath(_root), _store.LinksPath);
        Assert.Equal(FleetRoot.SyncEventsPath(_root), _store.EventsPath);
        Assert.Equal(FleetRoot.SyncStatePath(_root), _store.StatePath);
        Assert.False(_store.HasConfig);

        _store.SaveConfig(new FleetSyncConfig());

        Assert.True(_store.HasConfig);
        Assert.True(File.Exists(_store.ConfigPath));
    }

    [Fact]
    public void LoadConfigDefaultsAndRepairsMissingSections()
    {
        FleetSyncConfig defaults = _store.LoadConfig();
        Assert.Equal("github", defaults.Provider);
        Assert.NotNull(defaults.Board);
        Assert.Equal(6, defaults.Mapping.Count);

        _store.SaveConfig(new FleetSyncConfig
        {
            Board = null!,
            Mapping = null!,
        });
        FleetSyncConfig repaired = _store.LoadConfig();
        Assert.NotNull(repaired.Board);
        Assert.Equal(6, repaired.Mapping.Count);

        File.WriteAllText(_store.ConfigPath, "null");
        Assert.Equal("github", _store.LoadConfig().Provider);

        var custom = new FleetSyncConfig
        {
            Enabled = true,
            Provider = "gitlab",
            Mode = "pull",
            Board = new SyncBoardRef { Owner = "acme", Repo = "repo", Number = 2 },
            Mapping = new Dictionary<string, string>(StringComparer.Ordinal) { ["backlog"] = "Todo" },
            ImportNew = false,
        };
        _store.SaveConfig(custom);
        FleetSyncConfig loaded = _store.LoadConfig();
        Assert.True(loaded.Enabled);
        Assert.Equal("gitlab", loaded.Provider);
        Assert.Equal("pull", loaded.Mode);
        Assert.Equal("acme", loaded.Board.Owner);
        Assert.Equal(2, loaded.Board.Number);
        Assert.Single(loaded.Mapping);
        Assert.False(loaded.ImportNew);
    }

    [Fact]
    public void LinksRoundTripAndTolerateMissingCollections()
    {
        Assert.Empty(_store.LoadLinks().Links);

        var link = new SyncLink
        {
            TaskId = "T-1",
            Provider = "github",
            RemoteId = "24",
            RemoteNumber = "24",
            RemoteUrl = "https://github.com/acme/repo/issues/24",
        };
        _store.SaveLinks(new SyncLinkBook { Links = [link] });
        SyncLinkBook loaded = _store.LoadLinks();
        SyncLink single = Assert.Single(loaded.Links);
        Assert.Equal("T-1", single.TaskId);
        Assert.Equal("24", single.RemoteNumber);

        _store.SaveLinks(new SyncLinkBook { Links = null! });
        Assert.Empty(_store.LoadLinks().Links);
        Assert.False(File.Exists(Path.Combine(_root, FleetRoot.FleetDir, "sync", "missing.json")));

        File.WriteAllText(_store.LinksPath, "null");
        Assert.Empty(_store.LoadLinks().Links);
    }

    [Fact]
    public void StateRoundTripsAndToleratesNull()
    {
        Assert.Equal(0, _store.LoadState().Conflicts);

        _store.SaveState(new SyncState
        {
            LastRunAt = "2026-12-10T00:00:00Z",
            LastResult = "ok",
            Conflicts = 3,
        });
        SyncState loaded = _store.LoadState();
        Assert.Equal("2026-12-10T00:00:00Z", loaded.LastRunAt);
        Assert.Equal("ok", loaded.LastResult);
        Assert.Equal(3, loaded.Conflicts);

        File.WriteAllText(_store.StatePath, "null");
        Assert.Null(_store.LoadState().LastRunAt);
    }

    [Fact]
    public void AppendEventWritesCompactUtf8Lines()
    {
        _store.AppendEvent(new SyncEvent
        {
            At = "2026-12-10T00:00:00Z",
            Kind = "plan",
            Provider = "github",
            Action = "noop",
            TaskId = "T-1",
            RemoteId = "24",
            Detail = "first",
        });
        _store.AppendEvent(new SyncEvent
        {
            At = "2026-12-10T00:01:00Z",
            Kind = "run",
            Detail = "second",
        });

        var bytes = File.ReadAllBytes(_store.EventsPath);
        Assert.NotEqual(0xEF, bytes[0]);
        var text = Encoding.UTF8.GetString(bytes);
        var lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"kind\":\"plan\"", lines[0], StringComparison.Ordinal);
        Assert.Contains("\"detail\":\"second\"", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void ReferenceRequiresAnActiveMatchingLink()
    {
        Assert.Null(_store.Reference(""));
        Assert.Null(_store.Reference("   "));
        Assert.Null(_store.Reference("T-1"));

        _store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                Link("T-1", remoteNumber: "24"),
                Link("T-2", remoteNumber: "25", status: "inactive"),
                Link("T-3", remoteNumber: null, remoteId: "26"),
            ],
        });

        Assert.Equal("#24", _store.Reference("T-1"));
        Assert.Equal("#24", _store.Reference("  t-1  "));
        Assert.Null(_store.Reference("T-2"));
        Assert.Equal("#26", _store.Reference("T-3"));
        Assert.Null(_store.Reference("T-4"));
    }

    [Fact]
    public void ReferenceScansBackwardsAndSkipsUnusableLinks()
    {
        _store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                Link("T-1", remoteNumber: "1"),
                Link("T-1", remoteNumber: "not-a-reference"),
                Link("T-1", remoteNumber: "gh-99"),
                Link("T-1", remoteNumber: "98", status: "inactive"),
            ],
        });

        Assert.Equal("gh-99", _store.Reference("T-1"));
    }

    [Fact]
    public void ReferenceDerivesNumbersFromRemoteIdAndUrl()
    {
        _store.SaveLinks(new SyncLinkBook
        {
            Links =
            [
                Link("A", remoteNumber: " 25 "),
                Link("B", remoteNumber: "#26"),
                Link("C", remoteNumber: "!27"),
                Link("D", remoteNumber: "gh-28"),
                Link("E", remoteNumber: "gl-29"),
                Link("F", remoteNumber: "github-30"),
                Link("G", remoteNumber: "GITLAB-31"),
                Link("H", remoteNumber: "bad", remoteId: "32"),
                Link("I", remoteNumber: " ", remoteId: "33"),
                Link("J", remoteNumber: null, remoteId: "abc", remoteUrl: "https://example.test/issues/34"),
                Link("K", remoteNumber: null, remoteId: "abc", remoteUrl: "https://example.test/issues/not-a-number"),
                Link("L", remoteNumber: null, remoteId: null, remoteUrl: "not a url"),
                Link("M", remoteNumber: null, remoteId: null, remoteUrl: "https://example.test/issues/35"),
                Link("N", remoteNumber: new string('1', 33)),
                Link("O", remoteNumber: "a b"),
                Link("P", remoteNumber: "gh-"),
                Link("Q", remoteNumber: "#"),
                Link("R", remoteNumber: "!x"),
                Link("S", remoteNumber: "github-"),
                Link("T", remoteNumber: "GH-36"),
                Link("U", remoteNumber: null, remoteId: null, remoteUrl: null),
                Link("V", remoteNumber: "", remoteId: ""),
            ],
        });

        Assert.Equal("#25", _store.Reference("A"));
        Assert.Equal("#26", _store.Reference("B"));
        Assert.Equal("!27", _store.Reference("C"));
        Assert.Equal("gh-28", _store.Reference("D"));
        Assert.Equal("gl-29", _store.Reference("E"));
        Assert.Equal("github-30", _store.Reference("F"));
        Assert.Equal("GITLAB-31", _store.Reference("G"));
        Assert.Null(_store.Reference("H"));
        Assert.Equal("#33", _store.Reference("I"));
        Assert.Equal("#34", _store.Reference("J"));
        Assert.Null(_store.Reference("K"));
        Assert.Null(_store.Reference("L"));
        Assert.Equal("#35", _store.Reference("M"));
        Assert.Null(_store.Reference("N"));
        Assert.Null(_store.Reference("O"));
        Assert.Null(_store.Reference("P"));
        Assert.Null(_store.Reference("Q"));
        Assert.Null(_store.Reference("R"));
        Assert.Null(_store.Reference("S"));
        Assert.Equal("GH-36", _store.Reference("T"));
        Assert.Null(_store.Reference("U"));
        Assert.Null(_store.Reference("V"));
    }

    [Fact]
    public void LockedConfigIsReportedAsSyncIo()
    {
        _store.SaveConfig(new FleetSyncConfig());
        using var held = new FileStream(_store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        FleetException error = Assert.Throws<FleetException>(() => _store.LoadConfig());
        Assert.Equal("sync_io", error.Code);
    }

    [Fact]
    public void InvalidJsonIsReportedPerDocument()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_store.ConfigPath)!);
        File.WriteAllText(_store.ConfigPath, "{not-json");
        FleetException config = Assert.Throws<FleetException>(() => _store.LoadConfig());
        Assert.Equal("invalid_sync", config.Code);

        File.WriteAllText(_store.LinksPath, "{not-json");
        FleetException links = Assert.Throws<FleetException>(() => _store.LoadLinks());
        Assert.Equal("invalid_sync", links.Code);

        File.WriteAllText(_store.StatePath, "{not-json");
        FleetException state = Assert.Throws<FleetException>(() => _store.LoadState());
        Assert.Equal("invalid_sync", state.Code);
    }

    [Fact]
    public void SaveCleansUpTheTemporaryFileWhenTheTargetCannotBeReplaced()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_store.ConfigPath)!);
        Directory.CreateDirectory(_store.ConfigPath);

        Assert.ThrowsAny<IOException>(() => _store.SaveConfig(new FleetSyncConfig()));

        var tempFiles = Directory.GetFiles(
            Path.GetDirectoryName(_store.ConfigPath)!,
            "*.tmp",
            SearchOption.AllDirectories);
        Assert.Empty(tempFiles);
    }

    [Fact]
    public void SaveSwallowsDeleteFailuresThroughTheInjectedPort()
    {
        var attempted = new List<string>();
        var store = new FleetSyncStore(_root, TestClocks.Real(), TestFiles.FileSystem, deleteFile: path =>
        {
            attempted.Add(path);
            throw new IOException("simulated delete failure");
        });
        Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
        Directory.CreateDirectory(store.ConfigPath);

        IOException error = Assert.ThrowsAny<IOException>(() => store.SaveConfig(new FleetSyncConfig()));

        Assert.DoesNotContain("simulated delete failure", error.Message, StringComparison.Ordinal);
        var temporary = Assert.Single(attempted);
        Assert.EndsWith(".tmp", temporary, StringComparison.Ordinal);
        Assert.True(File.Exists(temporary));
    }

    [Fact]
    public void AcquireLockCreatesAFileAndReleasesItOnDispose()
    {
        using (Stream stream = _store.AcquireLock())
        {
            Assert.True(stream.CanWrite);
            Assert.True(File.Exists(FleetRoot.SyncLockPath(_root)));
        }

        using Stream again = _store.AcquireLock();
        Assert.True(again.CanWrite);
    }

    [Fact]
    public void AcquireLockFailsWhenAnotherProcessHoldsIt()
    {
        var lockPath = FleetRoot.SyncLockPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        FleetException error = Assert.Throws<FleetException>(() => _store.AcquireLock());
        Assert.Equal("sync_locked", error.Code);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static SyncLink Link(
        string taskId,
        string? remoteNumber = null,
        string? remoteId = null,
        string? remoteUrl = null,
        string status = "active") => new()
        {
            TaskId = taskId,
            Provider = "github",
            RemoteId = remoteId ?? "id-" + taskId,
            RemoteNumber = remoteNumber,
            RemoteUrl = remoteUrl ?? "tcp://example.test/" + taskId,
            Status = status,
        };
}
